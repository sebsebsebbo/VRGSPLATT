using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace VRGSplatt;

/// Uses COLMAP to triangulate a seed point cloud from the headset poses (and optionally
/// bundle-adjust those poses). The result is written back into transforms.json.
public static class Colmap
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static void Run(string dataset, string colmapExe, bool refine)
    {
        string tf = Path.Combine(dataset, "transforms.json");
        var t = JsonNode.Parse(File.ReadAllText(tf))!;
        var frames = t["frames"]!.AsArray();
        string work = Path.Combine(dataset, "colmap");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        string sparseIn = Path.Combine(work, "known"), sparseTri = Path.Combine(work, "tri"), sparseBa = Path.Combine(work, "ba");
        foreach (var d in new[] { sparseIn, sparseTri, sparseBa }) Directory.CreateDirectory(d);
        string db = Path.Combine(work, "database.db");
        string images = Path.Combine(dataset, "images");

        double fx = D(t["fl_x"]), fy = D(t["fl_y"]), cx = D(t["cx"]), cy = D(t["cy"]);
        string camParams = string.Join(",", new[] { fx, fy, cx, cy }.Select(v => v.ToString("R", C)));

        // One COLMAP camera per images/<camera>/ folder; each gets its own intrinsics below.
        Proc.Run(colmapExe, "feature_extractor", "--database_path", db, "--image_path", images,
            "--ImageReader.single_camera_per_folder", "1", "--ImageReader.camera_model", "PINHOLE",
            "--ImageReader.camera_params", camParams);

        // Rooms get revisited from many angles: exhaustive matching is worth it for small sets.
        if (frames.Count <= 400)
            Proc.Run(colmapExe, "exhaustive_matcher", "--database_path", db);
        else
            Proc.Run(colmapExe, "sequential_matcher", "--database_path", db, "--SequentialMatching.overlap", "30");

        var ids = ReadImageIds(db);

        // Known model: our poses as world->camera (OpenCV camera axes), intrinsics per camera.
        var sb = new StringBuilder();
        var camLines = new SortedDictionary<int, string>();
        foreach (var f in frames)
        {
            string name = Path.GetFileName(f!["file_path"]!.GetValue<string>());
            if (!ids.TryGetValue(name, out var img)) continue;
            camLines[img.CamId] = string.Format(C, "{0} PINHOLE {1} {2} {3:R} {4:R} {5:R} {6:R}",
                img.CamId, (int)D(f["w"] ?? t["w"]), (int)D(f["h"] ?? t["h"]),
                D(f["fl_x"] ?? t["fl_x"]), D(f["fl_y"] ?? t["fl_y"]), D(f["cx"] ?? t["cx"]), D(f["cy"] ?? t["cy"]));
            Mat4 c2wGl = Mat4.FromRows(Rows(f["transform_matrix"]!));
            Mat4 w2c = (c2wGl * Prepare.CvToGl).InverseRigid();
            var q = w2c.ToQuatWxyz();
            var tr = w2c.Translation;
            sb.AppendFormat(C, "{0} {1:R} {2:R} {3:R} {4:R} {5:R} {6:R} {7:R} {8} {9}\n\n",
                img.Id, q[0], q[1], q[2], q[3], tr[0], tr[1], tr[2], img.CamId, img.DbName);
        }
        File.WriteAllText(Path.Combine(sparseIn, "cameras.txt"), string.Join("\n", camLines.Values) + "\n");
        File.WriteAllText(Path.Combine(sparseIn, "images.txt"), sb.ToString());
        File.WriteAllText(Path.Combine(sparseIn, "points3D.txt"), "");

        Proc.Run(colmapExe, "point_triangulator", "--database_path", db, "--image_path", images,
            "--input_path", sparseIn, "--output_path", sparseTri);

        string final = sparseTri;
        if (refine)
        {
            Proc.Run(colmapExe, "bundle_adjuster", "--input_path", sparseTri, "--output_path", sparseBa,
                "--BundleAdjustment.refine_focal_length", "0",
                "--BundleAdjustment.refine_principal_point", "0",
                "--BundleAdjustment.refine_extra_params", "0");
            final = sparseBa;
        }
        Proc.Run(colmapExe, "model_converter", "--input_path", final, "--output_path", final, "--output_type", "TXT");

        var (points, meanErr) = ReadPoints(Path.Combine(final, "points3D.txt"));
        string ply = Path.Combine(dataset, "init_points.ply");
        Ply.WritePoints(ply, points);
        t["ply_file_path"] = "init_points.ply";
        Log.Info($"triangulated {points.Count} points, mean reprojection error {meanErr:F2} px");
        if (points.Count < frames.Count * 20 || meanErr > 2.0)
            Log.Warn("few points or high error: the headset poses may use a different convention. " +
                     "Re-run prepare with --axes gl|cv or --source unity and compare.");

        if (refine)
        {
            var refined = ReadImages(Path.Combine(final, "images.txt"));
            int updated = 0;
            foreach (var f in frames)
            {
                string name = Path.GetFileName(f!["file_path"]!.GetValue<string>());
                if (!refined.TryGetValue(name, out var w2c)) continue;
                f["transform_matrix"] = Prepare.ToJson(w2c.InverseRigid() * Prepare.CvToGl);
                updated++;
            }
            Log.Info($"refined {updated}/{frames.Count} camera poses");
        }
        Prepare.WriteJson(tf, t);
    }

    record DbImage(int Id, int CamId, string DbName);

    /// File name -> COLMAP image id, camera id and the name COLMAP stored (e.g. "cam1/x.jpg").
    static Dictionary<string, DbImage> ReadImageIds(string db)
    {
        var map = new Dictionary<string, DbImage>();
        using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT image_id, name, camera_id FROM images";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            map[Path.GetFileName(r.GetString(1))] = new DbImage(r.GetInt32(0), r.GetInt32(2), r.GetString(1).Replace('\\', '/'));
        return map;
    }

    static (List<PlyPoint>, double) ReadPoints(string path)
    {
        var pts = new List<PlyPoint>();
        double err = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith('#') || line.Trim().Length == 0) continue;
            var p = line.Split(' ');
            pts.Add(new PlyPoint(P(p[1]), P(p[2]), P(p[3]), byte.Parse(p[4]), byte.Parse(p[5]), byte.Parse(p[6])));
            err += P(p[7]);
        }
        return (pts, pts.Count > 0 ? err / pts.Count : double.NaN);
    }

    static Dictionary<string, Mat4> ReadImages(string path)
    {
        var map = new Dictionary<string, Mat4>();
        var lines = File.ReadLines(path).Where(l => !l.StartsWith('#')).ToList();
        for (int i = 0; i + 1 < lines.Count; i += 2)
        {
            var p = lines[i].Split(' ');
            if (p.Length < 10) { i--; continue; }
            var q = new[] { P(p[2]), P(p[3]), P(p[4]), P(p[1]) }; // to x,y,z,w
            map[Path.GetFileName(p[9])] = Mat4.FromPose(new[] { P(p[5]), P(p[6]), P(p[7]) }, q);
        }
        return map;
    }

    static double D(JsonNode? n) => n!.GetValue<double>();
    static double P(string s) => double.Parse(s, C);
    static double[][] Rows(JsonNode n) =>
        n.AsArray().Select(r => r!.AsArray().Select(v => v!.GetValue<double>()).ToArray()).ToArray();
}
