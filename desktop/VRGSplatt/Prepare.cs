using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace VRGSplatt;

public enum SourceFrame { Pico, Unity }
public enum CamAxes { Auto, Gl, Cv }

public record PrepareOptions(
    string Session,
    string Output,
    double DropBlurry = 0.10,
    int Every = 1,
    bool Flip = false,
    SourceFrame Source = SourceFrame.Pico,
    CamAxes Axes = CamAxes.Auto,
    bool UseExtrinsics = true,
    int SeedPoints = 150_000,
    double SeedMaxDepth = 6.0,
    WorldUp World = WorldUp.Colmap);

/// Colmap: world rotated 180° about X so +Y points down, the convention Brush/SuperSplat
/// viewers expect (otherwise scenes show upside down). Pico: the headset's own Y-up frame.
public enum WorldUp { Colmap, Pico }

/// One physical camera: intrinsics plus its pose in the head frame.
record CamDef(string Id, int W, int H, double Fx, double Fy, double Cx, double Cy, Mat4 Ext);

/// Converts a headset capture session into a Nerfstudio-style dataset that Brush loads directly.
public static class Prepare
{
    // OpenCV camera (x right, y down, z forward) <-> OpenGL camera (x right, y up, z back).
    public static readonly Mat4 CvToGl = Mat4.Diag(1, -1, -1, 1);

    public static void Run(PrepareOptions o)
    {
        var session = JsonNode.Parse(File.ReadAllText(Path.Combine(o.Session, "session.json")))!;
        var cams = LoadCameras(session, o);
        foreach (var c in cams.Values)
        {
            if (c.Fx <= 0 || c.Fy <= 0)
                throw new Exception($"session.json has no valid intrinsics for {c.Id} (fx/fy = 0). Was the camera open when the session started?");
            double off = Norm(c.Ext.Translation);
            if (off > 0.2) Log.Warn($"{c.Id}: head->camera offset is {off:F3} m, which is implausibly large; try --no-extrinsics");
        }
        string firstCam = cams.Keys.First();

        var frames = File.ReadLines(Path.Combine(o.Session, "frames.jsonl"))
            .Where(l => l.Trim().Length > 0)
            .Select(l => JsonNode.Parse(l)!)
            .Where(f => f["status"]?.GetValue<int>() != 0)
            .Where((_, i) => i % Math.Max(1, o.Every) == 0)
            .ToList();
        string CamOf(JsonNode f) => f["cam"]?.GetValue<string>() ?? firstCam;
        frames = frames.Where(f => cams.ContainsKey(CamOf(f))).ToList();
        Log.Info($"{frames.Count} frames with good tracking from {cams.Count} camera(s): " +
                 string.Join(", ", cams.Keys.Select(k => $"{k} {frames.Count(f => CamOf(f) == k)}")));

        // --- camera axes convention, judged from the first camera's head extrinsics ---
        var ext0 = cams[firstCam].Ext;
        bool cv = o.Axes switch
        {
            CamAxes.Cv => true,
            CamAxes.Gl => false,
            _ => Mat4.RotationAngleDeg(ext0, CvToGl) < Mat4.RotationAngleDeg(ext0, Mat4.Identity),
        };
        Log.Info(string.Join(", ", cams.Values.Select(c => $"{c.Id} offset {Norm(c.Ext.Translation) * 1000:F0} mm")) +
                 $"; camera axes treated as {(cv ? "OpenCV" : "OpenGL")}" + (o.Axes == CamAxes.Auto ? " (auto)" : ""));
        if (cams.Count > 1)
        {
            var c = cams.Values.ToArray();
            Log.Info($"stereo baseline {Dist(c[0].Ext.Translation, c[1].Ext.Translation) * 1000:F0} mm");
        }
        Mat4 world = o.World == WorldUp.Colmap ? Mat4.Diag(1, -1, -1, 1) : Mat4.Identity;

        // --- sharpness filter ---
        var sharp = new double[frames.Count];
        Parallel.For(0, frames.Count, i => sharp[i] = Sharpness(Path.Combine(o.Session, Name(frames[i]))));
        int drop = (int)(Math.Clamp(o.DropBlurry, 0, 0.9) * frames.Count);
        var keep = Enumerable.Range(0, frames.Count).OrderBy(i => sharp[i]).Skip(drop).OrderBy(i => i).ToList();
        Log.Info($"keeping {keep.Count}/{frames.Count} frames after dropping the blurriest {o.DropBlurry:P0}");

        // --- write dataset (images/<camera>/<file>, one folder per physical camera for COLMAP) ---
        if (Directory.Exists(Path.Combine(o.Output, "images"))) Directory.Delete(Path.Combine(o.Output, "images"), true);
        if (o.Flip) cams = cams.ToDictionary(kv => kv.Key, kv => kv.Value with { Cy = kv.Value.H - kv.Value.Cy });

        var outFrames = new JsonArray();
        var centres = new List<double[]>();
        var seed = new List<PlyPoint>();
        int seedPerFrame = keep.Count > 0 ? o.SeedPoints / keep.Count : 0;
        foreach (int i in keep)
        {
            var f = frames[i];
            var cam = cams[CamOf(f)];
            string src = Path.Combine(o.Session, Name(f));
            string name = Path.GetFileName(src);
            string rel = $"images/{cam.Id}/{name}";
            string dst = Path.Combine(o.Output, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            if (o.Flip) FlipVertical(src, dst);
            else File.Copy(src, dst, true);

            Mat4 head = Mat4.FromPose(Vec(f["pos"]!), Vec(f["rot_xyzw"]!));
            if (o.Source == SourceFrame.Unity) head = FlipZ(head);
            Mat4 c2w = world * head * cam.Ext;
            if (cv) c2w = c2w * CvToGl;
            centres.Add(c2w.Translation);
            if (seedPerFrame > 0)
                SeedFromFrame(dst, c2w, cam.Fx, cam.Fy, cam.Cx, cam.Cy, cam.W, seedPerFrame, o.SeedMaxDepth, new Random(i), seed);

            outFrames.Add(new JsonObject
            {
                ["file_path"] = rel,
                ["transform_matrix"] = ToJson(c2w),
                ["camera"] = cam.Id,
                ["fl_x"] = cam.Fx, ["fl_y"] = cam.Fy, ["cx"] = cam.Cx, ["cy"] = cam.Cy, ["w"] = cam.W, ["h"] = cam.H,
                ["t_ns"] = f["t_ns"]!.GetValue<long>(),
            });
        }

        var c0 = cams[firstCam];
        var transforms = new JsonObject
        {
            ["fl_x"] = c0.Fx, ["fl_y"] = c0.Fy, ["cx"] = c0.Cx, ["cy"] = c0.Cy, ["w"] = c0.W, ["h"] = c0.H,
            // The 4U frame-buffer API delivers undistorted images, so plain pinhole.
            ["camera_model"] = "PERSPECTIVE",
            ["source"] = new JsonObject
            {
                ["session"] = Path.GetFullPath(o.Session),
                ["pose_frame"] = o.Source.ToString(),
                ["camera_axes"] = cv ? "opencv" : "opengl",
                ["extrinsics"] = o.UseExtrinsics,
                ["flipped"] = o.Flip,
                ["world"] = o.World == WorldUp.Colmap ? "y-down (rotated 180° about X)" : "pico y-up",
                ["cameras"] = new JsonArray(cams.Keys.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
            },
            ["frames"] = outFrames,
        };
        if (seed.Count > 0)
        {
            // Brush v0.3 otherwise scatters random points only inside the camera-position box,
            // which for an inside-out room scan is a thin slab at head height.
            Ply.WritePoints(Path.Combine(o.Output, "init_points.ply"), seed);
            transforms["ply_file_path"] = "init_points.ply";
            Log.Info($"wrote {seed.Count} seed points along camera rays (0.3-{o.SeedMaxDepth:F1} m); 'colmap' replaces them with triangulated ones");
        }
        WriteJson(Path.Combine(o.Output, "transforms.json"), transforms);
        Report(centres.Where((_, k) => CamOf(frames[keep[k]]) == firstCam).ToList());
        Log.Info($"dataset written to {Path.GetFullPath(o.Output)}");
    }

    /// New sessions list every camera under "cameras"; older ones have a single camera at top level.
    static Dictionary<string, CamDef> LoadCameras(JsonNode s, PrepareOptions o)
    {
        Mat4 Ext(JsonNode? n)
        {
            var e = o.UseExtrinsics && n != null ? Mat4.FromPose(Vec(n["pos"]!), Vec(n["rot_xyzw"]!)) : Mat4.Identity;
            return o.Source == SourceFrame.Unity ? FlipZ(e) : e;
        }
        var map = new Dictionary<string, CamDef>();
        if (s["cameras"] is JsonArray arr)
        {
            foreach (var c in arr)
                map[c!["id"]!.GetValue<string>()] = new CamDef(c["id"]!.GetValue<string>(),
                    c["width"]!.GetValue<int>(), c["height"]!.GetValue<int>(),
                    c["fx"]!.GetValue<double>(), c["fy"]!.GetValue<double>(), c["cx"]!.GetValue<double>(), c["cy"]!.GetValue<double>(),
                    Ext(c["cam_in_head"]));
            return map;
        }
        bool right = (s["camera_mode"]?.GetValue<string>() ?? "").Contains("RIGHT");
        map["cam1"] = new CamDef("cam1", s["width"]!.GetValue<int>(), s["height"]!.GetValue<int>(),
            s["fx"]!.GetValue<double>(), s["fy"]!.GetValue<double>(), s["cx"]!.GetValue<double>(), s["cy"]!.GetValue<double>(),
            Ext(s[right ? "right_cam_in_head" : "left_cam_in_head"]));
        return map;
    }

    static void Report(List<double[]> c)
    {
        if (c.Count < 2) return;
        double path = 0;
        for (int i = 1; i < c.Count; i++) path += Dist(c[i], c[i - 1]);
        var min = Enumerable.Range(0, 3).Select(k => c.Min(p => p[k])).ToArray();
        var max = Enumerable.Range(0, 3).Select(k => c.Max(p => p[k])).ToArray();
        Log.Info($"camera path {path:F1} m, extent {max[0] - min[0]:F1} x {max[1] - min[1]:F1} x {max[2] - min[2]:F1} m (x, y, z)");
    }

    /// Coloured points at random depths along random pixel rays of one frame.
    static void SeedFromFrame(string image, Mat4 c2w, double fx, double fy, double cx, double cy, int fullW,
        int count, double maxDepth, Random rnd, List<PlyPoint> outPts)
    {
        using var codec = SKCodec.Create(image);
        if (codec == null) return;
        var size = codec.GetScaledDimensions(256f / codec.Info.Width);
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        codec.GetPixels(info, bmp.GetPixels());
        var px = bmp.GetPixelSpan();
        double scale = (double)fullW / info.Width;
        for (int n = 0; n < count; n++)
        {
            int x = rnd.Next(info.Width), y = rnd.Next(info.Height);
            double u = (x + 0.5) * scale, v = (y + 0.5) * scale;
            double d = 0.3 + rnd.NextDouble() * (maxDepth - 0.3);
            // OpenGL camera: +x right, +y up, looking down -z.
            double xc = (u - cx) / fx * d, yc = -(v - cy) / fy * d, zc = -d;
            int k = (y * info.Width + x) * 4;
            outPts.Add(new PlyPoint(
                c2w[0, 0] * xc + c2w[0, 1] * yc + c2w[0, 2] * zc + c2w[0, 3],
                c2w[1, 0] * xc + c2w[1, 1] * yc + c2w[1, 2] * zc + c2w[1, 3],
                c2w[2, 0] * xc + c2w[2, 1] * yc + c2w[2, 2] * zc + c2w[2, 3],
                px[k], px[k + 1], px[k + 2]));
        }
    }

    /// Mirror Z to convert between Unity's left-handed frame and a right-handed one.
    static Mat4 FlipZ(Mat4 m) => Mat4.Diag(1, 1, -1, 1) * m * Mat4.Diag(1, 1, -1, 1);

    static void FlipVertical(string src, string dst)
    {
        using var input = SKBitmap.Decode(src) ?? throw new Exception($"cannot decode {src}");
        var px = input.GetPixelSpan();
        int stride = input.RowBytes;
        var row = new byte[stride];
        for (int top = 0, bot = input.Height - 1; top < bot; top++, bot--)
        {
            px.Slice(top * stride, stride).CopyTo(row);
            px.Slice(bot * stride, stride).CopyTo(px.Slice(top * stride, stride));
            row.CopyTo(px.Slice(bot * stride, stride));
        }
        using var fs = File.Create(dst);
        input.Encode(fs, SKEncodedImageFormat.Jpeg, 95);
    }

    /// Variance of the Laplacian on a downscaled greyscale copy: higher is sharper.
    static double Sharpness(string path)
    {
        using var codec = SKCodec.Create(path) ?? throw new Exception($"cannot decode {path}");
        var size = codec.GetScaledDimensions(640f / codec.Info.Width); // JPEG decodes downscaled cheaply
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        codec.GetPixels(info, bmp.GetPixels());
        int w = info.Width, h = info.Height;
        var rgba = bmp.GetPixelSpan();
        var px = new byte[w * h];
        for (int i = 0; i < px.Length; i++)
            px[i] = (byte)((rgba[i * 4] * 77 + rgba[i * 4 + 1] * 150 + rgba[i * 4 + 2] * 29) >> 8);
        double sum = 0, sum2 = 0;
        int n = 0;
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                double l = px[i - 1] + px[i + 1] + px[i - w] + px[i + w] - 4.0 * px[i];
                sum += l; sum2 += l * l; n++;
            }
        double mean = sum / n;
        return sum2 / n - mean * mean;
    }

    static string Name(JsonNode f) => f["file"]!.GetValue<string>();
    static double[] Vec(JsonNode n) => n.AsArray().Select(x => x!.GetValue<double>()).ToArray();
    static double Norm(double[] v) => Math.Sqrt(v.Sum(x => x * x));
    static double Dist(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

    public static JsonArray ToJson(Mat4 m) =>
        new(m.ToRows().Select(r => (JsonNode)new JsonArray(r.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray())).ToArray());

    public static void WriteJson(string path, JsonNode node) =>
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}
