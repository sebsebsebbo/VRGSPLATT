using System.Text.Json.Nodes;

namespace PicoSplat;

/// Turns a prepared + COLMAP-refined dataset of a 4D clip (transforms.json with t_ns per frame,
/// init_points.ply) into the D-NeRF / "Blender" layout that 4DGaussians loads:
///   transforms_train.json / transforms_test.json  frames with file_path (no extension), time 0..1,
///                                                 OpenGL camera-to-world transform_matrix
///   fused.ply                                     initial points (xyz, normals, rgb)
///   images/<cam>/...                              copied JPEGs (train with --extension .jpg)
/// Left and right images of a pair share one timestamp, so they get the same time value.
public static class Prepare4D
{
    public static void Run(string dataset, string output, int testEvery, double pointPercentile)
    {
        var t = JsonNode.Parse(File.ReadAllText(Path.Combine(dataset, "transforms.json")))!;
        var frames = t["frames"]!.AsArray().Select(f => f!).ToList();
        if (frames.Count == 0) throw new Exception("transforms.json has no frames");
        if (frames.Any(f => f["t_ns"] == null)) throw new Exception("frames have no t_ns (dataset from an old picosplat?)");

        // A stereo pair shares its file stem (<yyyyMMdd_HHmmss_fff>_camN) but its two timestamps can
        // differ by a few ms, so each pair's time is the earliest t_ns of the images with that stem.
        static string PairKey(JsonNode f)
        {
            string stem = Path.GetFileNameWithoutExtension(f["file_path"]!.GetValue<string>());
            int us = stem.LastIndexOf("_cam", StringComparison.Ordinal);
            return us > 0 ? stem[..us] : stem;
        }
        var pairT = frames.GroupBy(PairKey).ToDictionary(g => g.Key, g => g.Min(f => f["t_ns"]!.GetValue<long>()));
        long TimeOf(JsonNode f) => pairT[PairKey(f)];
        long t0 = pairT.Values.Min(), t1 = pairT.Values.Max();
        double span = Math.Max(1, t1 - t0);
        var times = pairT.Values.Distinct().OrderBy(x => x).ToList();
        Log.Info($"{frames.Count} images at {times.Count} time steps over {span / 1e9:F1} s ({(times.Count - 1) / (span / 1e9):F1} fps)");

        // Hold out every Nth time step (all its cameras) as a test view; 4DGaussians merges them back unless --eval.
        var testTimes = testEvery > 0 ? times.Where((_, i) => i % testEvery == testEvery / 2).ToHashSet() : new HashSet<long>();

        if (Directory.Exists(Path.Combine(output, "images"))) Directory.Delete(Path.Combine(output, "images"), true);
        var train = new JsonArray();
        var test = new JsonArray();
        foreach (var f in frames)
        {
            string rel = f["file_path"]!.GetValue<string>();
            string dst = Path.Combine(output, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(dataset, rel), dst, true);
            long tn = TimeOf(f);
            var o = new JsonObject
            {
                ["file_path"] = Path.ChangeExtension(rel, null).Replace('\\', '/'),
                ["time"] = Math.Round((tn - t0) / span, 6),
                ["camera"] = f["camera"]?.GetValue<string>(),
                ["transform_matrix"] = f["transform_matrix"]!.DeepClone(),
            };
            (testTimes.Contains(tn) ? test : train).Add(o);
        }

        // Initial points: the COLMAP cloud, minus far outliers (they would stretch the deformation grid).
        string ply = Path.Combine(dataset, t["ply_file_path"]?.GetValue<string>() ?? "init_points.ply");
        if (!File.Exists(ply)) throw new Exception($"no point cloud at {ply} (run `picosplat colmap <dataset> --refine` first)");
        var pts = Ply.ReadPoints(ply);
        var centre = new double[3];
        for (int k = 0; k < 3; k++) centre[k] = Median(pts.Select(p => k == 0 ? p.X : k == 1 ? p.Y : p.Z));
        var dist = pts.Select(p => Math.Sqrt(Sq(p.X - centre[0]) + Sq(p.Y - centre[1]) + Sq(p.Z - centre[2]))).ToArray();
        double cut = dist.OrderBy(x => x).ElementAt((int)Math.Clamp(pointPercentile / 100 * (dist.Length - 1), 0, dist.Length - 1));
        var kept = pts.Where((_, i) => dist[i] <= cut).ToList();
        Ply.WritePoints(Path.Combine(output, "fused.ply"), kept, withNormals: true);
        Log.Info($"fused.ply: {kept.Count}/{pts.Count} points (dropped beyond {cut:F1} m from the median)");

        // 4DGaussians scales every learning rate by the camera-centre spread ("radius"), which for a
        // near-static 4D clip is ~0.1 m and would freeze the deformation. scene_radius (read by our
        // patched loader) uses the median camera->point distance instead, like an orbit capture would.
        var camC = frames.Select(f => f["transform_matrix"]!.AsArray().Select(r => r![3]!.GetValue<double>()).Take(3).ToArray()).ToList();
        var mc = Enumerable.Range(0, 3).Select(k => camC.Average(c => c[k])).ToArray();
        double camSpread = camC.Max(c => Math.Sqrt(Sq(c[0] - mc[0]) + Sq(c[1] - mc[1]) + Sq(c[2] - mc[2]))) * 1.1;
        double sceneRadius = Math.Max(camSpread, Median(kept.Select(p => Math.Sqrt(Sq(p.X - mc[0]) + Sq(p.Y - mc[1]) + Sq(p.Z - mc[2])))));
        Log.Info($"scene radius {sceneRadius:F2} m (camera spread alone: {camSpread:F2} m)");

        double flx = t["fl_x"]!.GetValue<double>(), w = t["w"]!.GetValue<double>();
        JsonObject Doc(JsonArray fr) => new()
        {
            ["camera_angle_x"] = 2 * Math.Atan(w / (2 * flx)),
            ["fl_x"] = flx, ["w"] = w, ["h"] = t["h"]!.GetValue<double>(),
            ["duration_s"] = span / 1e9,
            ["scene_radius"] = sceneRadius,
            ["frames"] = fr,
        };
        Prepare.WriteJson(Path.Combine(output, "transforms_train.json"), Doc(train));
        Prepare.WriteJson(Path.Combine(output, "transforms_test.json"), Doc(test));
        Log.Info($"train {train.Count} / test {test.Count} images");
        Log.Info($"4D dataset written to {Path.GetFullPath(output)}");
    }

    static double Sq(double x) => x * x;
    static double Median(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a[a.Length / 2]; }
}
