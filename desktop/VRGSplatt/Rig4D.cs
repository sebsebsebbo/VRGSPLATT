using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace VRGSplatt;

/// Two (or more) headsets filming one moving scene -> one 4DGaussians dataset.
///
/// Each headset contributes a SCAN session (walk around the room) and a 4D clip recorded in the
/// same app run (same tracking origin). Steps:
///  1. prepare each scan + clip in the headset's own (metric) frame
///  2. one joint COLMAP SfM over all scans -> a common, arbitrary-scale world
///  3. per headset, a similarity transform (scale, rotation, translation) from its own frame into
///     that world, fitted on its scan camera centres (Horn's closed form)
///  4. everything is expressed in the FIRST headset's frame (metric), clips mapped across
///  5. clocks: Quest t_ns is already Unix time; PICO t_ns is boot time, mapped with
///     min(recv_unix_ns - t_ns); only the overlapping time window is kept
///  6. D-NeRF layout with a per-frame camera_angle_x (headsets have different FoV)
public static class Rig4D
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public record Rig(string Scan, string Clip);

    public static void Run(IReadOnlyList<Rig> rigs, string output, string colmap, int maxScanImagesPerRig,
        Dictionary<string, double> offsetMs, int testEvery, double pointPercentile)
    {
        string work = Path.Combine(output, "work");
        Directory.CreateDirectory(work);

        // ---- 1. prepare every session in its own headset frame
        var devs = new List<(string key, string scanDir, string clipDir, string clipSession)>();
        foreach (var r in rigs)
        {
            string key = DeviceKey(r.Clip);
            if (devs.Any(d => d.key == key)) key += devs.Count;
            if (DeviceKey(r.Scan) != DeviceKey(r.Clip)) throw new Exception($"{r.Scan} and {r.Clip} come from different headsets");
            if (Mode(r.Clip) != "4d") Log.Warn($"{r.Clip} is not a 4D-mode session");
            string scanDir = Path.Combine(work, $"{key}_scan"), clipDir = Path.Combine(work, $"{key}_clip");
            Log.Step($"{key}: preparing scan {Path.GetFileName(r.Scan)} and clip {Path.GetFileName(r.Clip)}");
            Prepare.Run(new PrepareOptions(r.Scan, scanDir, DropBlurry: 0.25, Source: PoseFrame(r.Scan), SeedPoints: 0));
            Prepare.Run(new PrepareOptions(r.Clip, clipDir, DropBlurry: 0, Source: PoseFrame(r.Clip), SeedPoints: 0));
            devs.Add((key, scanDir, clipDir, r.Clip));
        }

        // ---- 2. joint SfM over the scans
        Log.Step("Joint COLMAP reconstruction of all scans (aligns the headsets; several minutes)");
        string jdir = Path.Combine(work, "joint");
        if (Directory.Exists(jdir)) Directory.Delete(jdir, true);
        string jimg = Path.Combine(jdir, "images"), db = Path.Combine(jdir, "database.db"), sparse = Path.Combine(jdir, "sparse");
        Directory.CreateDirectory(sparse);
        // colmap name -> (device, prepared GL camera-to-world)
        var scanPose = new Dictionary<string, (string dev, Mat4 c2w)>();
        foreach (var d in devs)
        {
            var t = Load(Path.Combine(d.scanDir, "transforms.json"));
            var frames = t["frames"]!.AsArray().Select(f => f!).ToList();
            int step = Math.Max(1, (int)Math.Ceiling(frames.Count / (double)maxScanImagesPerRig));
            foreach (var g in frames.Where((_, i) => i % step == 0).GroupBy(f => f["camera"]!.GetValue<string>()))
            {
                string folder = $"{d.key}_{g.Key}";
                Directory.CreateDirectory(Path.Combine(jimg, folder));
                var list = new List<string>();
                foreach (var f in g)
                {
                    string rel = f["file_path"]!.GetValue<string>();
                    string name = $"{folder}/{Path.GetFileName(rel)}";
                    File.Copy(Path.Combine(d.scanDir, rel), Path.Combine(jimg, name), true);
                    list.Add(name);
                    scanPose[name] = (d.key, Mat4.FromRows(Rows(f["transform_matrix"]!)));
                }
                string listFile = Path.Combine(jdir, $"{folder}.txt");
                File.WriteAllLines(listFile, list);
                var f0 = g.First();
                string cam = string.Join(",", new[] { "fl_x", "fl_y", "cx", "cy" }.Select(k => f0[k]!.GetValue<double>().ToString("R", C)));
                Proc.Run(colmap, "feature_extractor", "--database_path", db, "--image_path", jimg, "--image_list_path", listFile,
                    "--ImageReader.single_camera", "1", "--ImageReader.camera_model", "PINHOLE", "--ImageReader.camera_params", cam);
            }
        }
        Log.Info($"{scanPose.Count} scan images from {devs.Count} headsets");
        Proc.Run(colmap, "exhaustive_matcher", "--database_path", db);
        Proc.Run(colmap, "mapper", "--database_path", db, "--image_path", jimg, "--output_path", sparse,
            "--Mapper.ba_refine_focal_length", "0", "--Mapper.ba_refine_principal_point", "0", "--Mapper.ba_refine_extra_params", "0");

        // Pick the model that registers the most images from every headset.
        string? best = null; int bestScore = -1;
        foreach (var m in Directory.GetDirectories(sparse))
        {
            Proc.Run(colmap, "model_converter", "--input_path", m, "--output_path", m, "--output_type", "TXT");
            var imgs = ReadImageNames(Path.Combine(m, "images.txt"));
            int score = devs.Min(d => imgs.Count(n => n.StartsWith(d.key + "_")));
            Log.Info($"model {Path.GetFileName(m)}: " + string.Join(", ", devs.Select(d => $"{d.key} {imgs.Count(n => n.StartsWith(d.key + "_"))}")));
            if (score > bestScore) { bestScore = score; best = m; }
        }
        if (best == null || bestScore < 10)
            throw new Exception("COLMAP could not register both headsets' scans into one model. Scan more of the same areas " +
                                "with both headsets (overlapping views of the room, good light).");
        var colmapW2c = ReadImagePoses(Path.Combine(best, "images.txt"));

        // ---- 3. per-headset similarity: own frame -> COLMAP world
        var toWorld = new Dictionary<string, Sim3>();
        foreach (var d in devs)
        {
            var a = new List<double[]>(); var b = new List<double[]>();
            foreach (var (name, w2c) in colmapW2c)
                if (scanPose.TryGetValue(name, out var p) && p.dev == d.key)
                {
                    a.Add(p.c2w.Translation);
                    b.Add(w2c.InverseRigid().Translation);
                }
            var s = Sim3.Fit(a, b);
            toWorld[d.key] = s;
            double rms = Math.Sqrt(a.Zip(b, (x, y) => Sq(Sub(s.Apply(x), y))).Average()) / s.Scale; // in metres
            Log.Info($"{d.key}: {a.Count} scan cameras aligned, residual {rms * 100:F1} cm (RMS), COLMAP scale {s.Scale:F3}");
            if (rms > 0.10) Log.Warn($"{d.key}: alignment residual is large; the 4D result may show doubled geometry");
        }
        var refKey = devs[0].key;
        var worldToRef = toWorld[refKey].Inverse();
        foreach (var d in devs.Skip(1))
        {
            var rel = worldToRef.Then(toWorld[d.key]);
            Log.Info($"{d.key} -> {refKey}: scale {rel.Scale:F3} (should be ~1: both headsets track in metres)");
        }

        // ---- 4. points (COLMAP world -> reference frame)
        var pts = ReadPoints(Path.Combine(best, "points3D.txt"))
            .Select(p => { var x = worldToRef.Apply(new[] { p.X, p.Y, p.Z }); return p with { X = x[0], Y = x[1], Z = x[2] }; }).ToList();

        // ---- 5. clips: poses into the reference frame, times onto Unix time
        var all = new List<(string dev, JsonNode f, Mat4 c2w, long tUnix, string pairKey, double fovx, string src)>();
        // Clap start (apps 2026-11-29+): every headset stored when it heard the same clap, on its own clock.
        // Shifting each clip so the claps coincide removes the headsets' clock disagreement.
        var claps = devs.ToDictionary(d => d.key, d =>
        {
            var sj = JsonNode.Parse(File.ReadAllText(Path.Combine(d.clipSession, "session.json")))!;
            return sj["sync"]?["clap_unix_ns"]?.GetValue<long>() ?? 0L;
        });
        bool clapSync = claps.Values.All(v => v != 0);
        // Headset clocks agree to well under a second, so claps further apart than that were different claps
        // (one headset missed the first): lining those up would put the clips seconds out of step.
        if (clapSync && claps.Values.Max() - claps.Values.Min() > 1_500_000_000L)
        {
            Log.Info($"clap sync: the clips' claps are {(claps.Values.Max() - claps.Values.Min()) / 1e9:F1} s apart - different claps, using the clocks instead");
            clapSync = false;
        }
        if (clapSync) Log.Info("clap sync: all clips started from the same clap - lining them up on it");
        else if (claps.Values.Any(v => v != 0)) Log.Info("clap sync: only some clips have a clap - using the clocks");
        foreach (var d in devs)
        {
            var rel = worldToRef.Then(toWorld[d.key]);
            var t = Load(Path.Combine(d.clipDir, "transforms.json"));
            var raw = File.ReadLines(Path.Combine(d.clipSession, "frames.jsonl")).Where(l => l.Trim().Length > 0)
                .Select(l => JsonNode.Parse(l)!).ToDictionary(f => Path.GetFileName(f["file"]!.GetValue<string>()));
            long offset = ClockOffset(raw.Values, d.key);
            if (clapSync && d.key != devs[0].key)
            {
                long shift = claps[devs[0].key] - claps[d.key];
                offset += shift;
                Log.Info($"{d.key}: clap sync shift {shift / 1e6:+0.0;-0.0} ms (clock disagreement with {devs[0].key})");
            }
            if (offsetMs.TryGetValue(d.key, out var extra)) { offset += (long)(extra * 1e6); Log.Info($"{d.key}: manual clock shift {extra:F0} ms"); }
            foreach (var f in t["frames"]!.AsArray().Select(x => x!))
            {
                string rp = f["file_path"]!.GetValue<string>(), file = Path.GetFileName(rp);
                long tn = raw[file]["t_ns"]!.GetValue<long>() + offset;
                Mat4 c2w = rel.ApplyPose(Mat4.FromRows(Rows(f["transform_matrix"]!)));
                double fovx = 2 * Math.Atan(f["w"]!.GetValue<double>() / (2 * f["fl_x"]!.GetValue<double>()));
                string stem = Path.GetFileNameWithoutExtension(file);
                all.Add((d.key, f, c2w, tn, d.key + ":" + stem[..stem.LastIndexOf("_cam", StringComparison.Ordinal)], fovx, Path.Combine(d.clipDir, rp)));
            }
        }
        // One time per stereo pair (L/R may differ by a few ms).
        var pairT = all.GroupBy(x => x.pairKey).ToDictionary(g => g.Key, g => g.Min(x => x.tUnix));
        long start = devs.Max(d => all.Where(x => x.dev == d.key).Min(x => pairT[x.pairKey]));
        long end = devs.Min(d => all.Where(x => x.dev == d.key).Max(x => pairT[x.pairKey]));
        foreach (var d in devs)
        {
            var mine = all.Where(x => x.dev == d.key).Select(x => pairT[x.pairKey]).ToList();
            Log.Info($"{d.key}: clip {(mine.Min() - start) / 1e9:+0.00;-0.00} s .. {(mine.Max() - start) / 1e9:+0.00;-0.00} s relative to the shared start");
        }
        if (end <= start) throw new Exception("the clips do not overlap in time (were they recorded together? check both headsets' clocks)");
        double span = end - start;
        var keep = all.Where(x => pairT[x.pairKey] >= start && pairT[x.pairKey] <= end).ToList();
        Log.Info($"shared window {span / 1e9:F1} s: keeping {keep.Count}/{all.Count} images");

        // ---- 6. write the dataset
        Log.Step("Writing 4DGaussians dataset");
        if (Directory.Exists(Path.Combine(output, "images"))) Directory.Delete(Path.Combine(output, "images"), true);
        var times = keep.Select(x => pairT[x.pairKey]).Distinct().OrderBy(v => v).ToList();
        var testTimes = testEvery > 0 ? times.Where((_, i) => i % testEvery == testEvery / 2).ToHashSet() : new HashSet<long>();
        var train = new JsonArray(); var test = new JsonArray();
        foreach (var x in keep.OrderBy(x => pairT[x.pairKey]))
        {
            string cam = x.f["camera"]!.GetValue<string>();
            string rel = $"images/{x.dev}_{cam}/{Path.GetFileName(x.src)}";
            Directory.CreateDirectory(Path.Combine(output, Path.GetDirectoryName(rel)!));
            File.Copy(x.src, Path.Combine(output, rel), true);
            long tn = pairT[x.pairKey];
            var o = new JsonObject
            {
                ["file_path"] = Path.ChangeExtension(rel, null).Replace('\\', '/'),
                ["time"] = Math.Round((tn - start) / span, 6),
                ["camera"] = $"{x.dev}_{cam}",
                ["camera_angle_x"] = x.fovx,
                ["transform_matrix"] = Prepare.ToJson(x.c2w),
            };
            (testTimes.Contains(tn) ? test : train).Add(o);
        }
        var centres = keep.Select(x => x.c2w.Translation).ToList();
        var mc = Enumerable.Range(0, 3).Select(k => centres.Average(c => c[k])).ToArray();
        var dist = pts.Select(p => Math.Sqrt(Sq(Sub(new[] { p.X, p.Y, p.Z }, mc)))).ToArray();
        double cut = dist.Length > 0 ? dist.OrderBy(v => v).ElementAt((int)(pointPercentile / 100 * (dist.Length - 1))) : 0;
        var kept = pts.Where((_, i) => dist[i] <= cut).ToList();
        Ply.WritePoints(Path.Combine(output, "fused.ply"), kept, withNormals: true);
        double camSpread = centres.Max(c => Math.Sqrt(Sq(Sub(c, mc)))) * 1.1;
        double radius = Math.Max(camSpread, kept.Count > 0 ? Median(dist.Where(v => v <= cut)) : camSpread);

        JsonObject Doc(JsonArray fr) => new()
        {
            ["camera_angle_x"] = keep[0].fovx,
            ["duration_s"] = span / 1e9,
            ["scene_radius"] = radius,
            ["rig"] = new JsonArray(devs.Select(d => (JsonNode)JsonValue.Create(d.key)!).ToArray()),
            ["frames"] = fr,
        };
        Prepare.WriteJson(Path.Combine(output, "transforms_train.json"), Doc(train));
        Prepare.WriteJson(Path.Combine(output, "transforms_test.json"), Doc(test));
        Log.Info($"{times.Count} time steps, train {train.Count} / test {test.Count} images; {kept.Count} points; scene radius {radius:F2} m");
        Log.Info($"4D dataset written to {Path.GetFullPath(output)}");
    }

    /// Boot-clock -> Unix offset. Quest timestamps are already Unix (~1.8e18 ns).
    static long ClockOffset(IEnumerable<JsonNode> frames, string dev)
    {
        var fs = frames.ToList();
        if (fs.First()["t_ns"]!.GetValue<long>() > 1_000_000_000_000_000_000L) { Log.Info($"{dev}: timestamps already Unix time"); return 0; }
        var withRecv = fs.Where(f => f["recv_unix_ns"] != null).ToList();
        if (withRecv.Count == 0) throw new Exception($"{dev}: boot-clock timestamps without recv_unix_ns (record the clip with the updated app)");
        var d = withRecv.Select(f => f["recv_unix_ns"]!.GetValue<long>() - f["t_ns"]!.GetValue<long>()).OrderBy(v => v).ToList();
        Log.Info($"{dev}: boot clock -> Unix offset from {d.Count} frames (receive latency spread {(d[d.Count / 2] - d[0]) / 1e6:F0} ms median-min)");
        return d[0];
    }

    static string DeviceKey(string session)
    {
        string dev = Load(Path.Combine(session, "session.json"))["device"]?.GetValue<string>() ?? "";
        return dev.Contains("Quest", StringComparison.OrdinalIgnoreCase) || dev.Contains("Oculus", StringComparison.OrdinalIgnoreCase)
               || dev.Contains("Meta", StringComparison.OrdinalIgnoreCase) ? "quest" : "pico";
    }
    static string Mode(string session) => Load(Path.Combine(session, "session.json"))["mode"]?.GetValue<string>() ?? "scan";
    static SourceFrame PoseFrame(string session) =>
        Load(Path.Combine(session, "session.json"))["pose_frame"]?.GetValue<string>() == "unity" ? SourceFrame.Unity : SourceFrame.Pico;

    static JsonNode Load(string path) => JsonNode.Parse(File.ReadAllText(path))!;
    static double[][] Rows(JsonNode n) => n.AsArray().Select(r => r!.AsArray().Select(v => v!.GetValue<double>()).ToArray()).ToArray();
    static double P(string s) => double.Parse(s, C);
    static double Sq(double[] v) => v.Sum(x => x * x);
    static double[] Sub(double[] a, double[] b) => a.Zip(b, (x, y) => x - y).ToArray();
    static double Median(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }

    static List<string> ReadImageNames(string path) => ReadImagePoses(path).Select(kv => kv.Key).ToList();

    /// COLMAP images.txt -> name ("<folder>/<file>") -> world-to-camera (OpenCV axes).
    static List<KeyValuePair<string, Mat4>> ReadImagePoses(string path)
    {
        var res = new List<KeyValuePair<string, Mat4>>();
        var lines = File.ReadLines(path).Where(l => !l.StartsWith('#')).ToList();
        for (int i = 0; i + 1 < lines.Count; i += 2)
        {
            var p = lines[i].Split(' ');
            if (p.Length < 10) { i--; continue; }
            var q = new[] { P(p[2]), P(p[3]), P(p[4]), P(p[1]) };
            res.Add(new(p[9].Replace('\\', '/'), Mat4.FromPose(new[] { P(p[5]), P(p[6]), P(p[7]) }, q)));
        }
        return res;
    }

    static List<PlyPoint> ReadPoints(string path)
    {
        var pts = new List<PlyPoint>();
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith('#') || line.Trim().Length == 0) continue;
            var p = line.Split(' ');
            pts.Add(new PlyPoint(P(p[1]), P(p[2]), P(p[3]), byte.Parse(p[4]), byte.Parse(p[5]), byte.Parse(p[6])));
        }
        return pts;
    }
}

/// x -> Scale * R x + T
public readonly record struct Sim3(double Scale, double[,] R, double[] T)
{
    public double[] Apply(double[] x)
    {
        var y = new double[3];
        for (int i = 0; i < 3; i++) y[i] = Scale * (R[i, 0] * x[0] + R[i, 1] * x[1] + R[i, 2] * x[2]) + T[i];
        return y;
    }

    /// Camera-to-world pose under this similarity: rotation R*Rc, centre Apply(centre).
    public Mat4 ApplyPose(Mat4 c2w)
    {
        var m = new double[16];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                m[i * 4 + j] = R[i, 0] * c2w[0, j] + R[i, 1] * c2w[1, j] + R[i, 2] * c2w[2, j];
        var c = Apply(c2w.Translation);
        m[3] = c[0]; m[7] = c[1]; m[11] = c[2]; m[15] = 1;
        return new Mat4(m);
    }

    public Sim3 Inverse()
    {
        var rt = new double[3, 3];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) rt[i, j] = R[j, i];
        var t = new double[3];
        for (int i = 0; i < 3; i++) t[i] = -(rt[i, 0] * T[0] + rt[i, 1] * T[1] + rt[i, 2] * T[2]) / Scale;
        return new Sim3(1 / Scale, rt, t);
    }

    /// this ∘ inner: first inner, then this.
    public Sim3 Then(Sim3 inner)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i, j] = R[i, 0] * inner.R[0, j] + R[i, 1] * inner.R[1, j] + R[i, 2] * inner.R[2, j];
        return new Sim3(Scale * inner.Scale, r, Apply(inner.T));
    }

    /// Least-squares similarity b ≈ s R a + t (Horn 1987, quaternion closed form).
    public static Sim3 Fit(IReadOnlyList<double[]> a, IReadOnlyList<double[]> b)
    {
        if (a.Count < 3) throw new Exception("need at least 3 cameras to align a headset");
        var ca = new double[3]; var cb = new double[3];
        for (int k = 0; k < 3; k++) { ca[k] = a.Average(p => p[k]); cb[k] = b.Average(p => p[k]); }
        var S = new double[3, 3]; double na = 0, nb = 0;
        for (int n = 0; n < a.Count; n++)
            for (int i = 0; i < 3; i++)
            {
                double ai = a[n][i] - ca[i];
                na += ai * ai; nb += (b[n][i] - cb[i]) * (b[n][i] - cb[i]);
                for (int j = 0; j < 3; j++) S[i, j] += ai * (b[n][j] - cb[j]);
            }
        double sxx = S[0, 0], sxy = S[0, 1], sxz = S[0, 2], syx = S[1, 0], syy = S[1, 1], syz = S[1, 2], szx = S[2, 0], szy = S[2, 1], szz = S[2, 2];
        var N = new double[4, 4]
        {
            { sxx + syy + szz, syz - szy,        szx - sxz,        sxy - syx },
            { syz - szy,       sxx - syy - szz,  sxy + syx,        szx + sxz },
            { szx - sxz,       sxy + syx,       -sxx + syy - szz,  syz + szy },
            { sxy - syx,       szx + sxz,        syz + szy,       -sxx - syy + szz },
        };
        var q = MaxEigenvector(N); // (w, x, y, z)
        double w = q[0], x = q[1], y = q[2], z = q[3];
        var R = new double[3, 3]
        {
            { 1 - 2 * (y * y + z * z), 2 * (x * y - w * z),     2 * (x * z + w * y) },
            { 2 * (x * y + w * z),     1 - 2 * (x * x + z * z), 2 * (y * z - w * x) },
            { 2 * (x * z - w * y),     2 * (y * z + w * x),     1 - 2 * (x * x + y * y) },
        };
        double s = Math.Sqrt(nb / na);
        var t = new double[3];
        for (int i = 0; i < 3; i++) t[i] = cb[i] - s * (R[i, 0] * ca[0] + R[i, 1] * ca[1] + R[i, 2] * ca[2]);
        return new Sim3(s, R, t);
    }

    /// Jacobi eigen-decomposition of a symmetric 4x4; returns the eigenvector of the largest eigenvalue.
    static double[] MaxEigenvector(double[,] A)
    {
        var a = (double[,])A.Clone();
        var v = new double[4, 4];
        for (int i = 0; i < 4; i++) v[i, i] = 1;
        for (int sweep = 0; sweep < 100; sweep++)
        {
            double off = 0;
            for (int p = 0; p < 4; p++) for (int q = p + 1; q < 4; q++) off += a[p, q] * a[p, q];
            if (off < 1e-24) break;
            for (int p = 0; p < 4; p++)
                for (int q = p + 1; q < 4; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-300) continue;
                    double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    if (theta == 0) t = 1;
                    double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
                    for (int k = 0; k < 4; k++)
                    {
                        double akp = a[k, p], akq = a[k, q];
                        a[k, p] = c * akp - s * akq; a[k, q] = s * akp + c * akq;
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        double apk = a[p, k], aqk = a[q, k];
                        a[p, k] = c * apk - s * aqk; a[q, k] = s * apk + c * aqk;
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        double vkp = v[k, p], vkq = v[k, q];
                        v[k, p] = c * vkp - s * vkq; v[k, q] = s * vkp + c * vkq;
                    }
                }
        }
        int best = 0;
        for (int i = 1; i < 4; i++) if (a[i, i] > a[best, best]) best = i;
        var e = new double[4];
        for (int k = 0; k < 4; k++) e[k] = v[k, best];
        double n = Math.Sqrt(e.Sum(x => x * x));
        return e.Select(x => x / n).ToArray();
    }
}
