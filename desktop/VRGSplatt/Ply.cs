using System.Text;

namespace VRGSplatt;

public record struct PlyPoint(double X, double Y, double Z, byte R, byte G, byte B);

public static class Ply
{
    /// Binary point cloud (xyz + rgb); Brush accepts this as `ply_file_path` initialisation.
    /// withNormals adds zero nx/ny/nz, which 4DGaussians' fetchPly requires.
    public static void WritePoints(string path, IReadOnlyCollection<PlyPoint> pts, bool withNormals = false)
    {
        using var fs = File.Create(path);
        fs.Write(Encoding.ASCII.GetBytes(
            "ply\nformat binary_little_endian 1.0\n" +
            $"element vertex {pts.Count}\n" +
            "property float x\nproperty float y\nproperty float z\n" +
            (withNormals ? "property float nx\nproperty float ny\nproperty float nz\n" : "") +
            "property uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n"));
        using var bw = new BinaryWriter(fs);
        foreach (var p in pts)
        {
            bw.Write((float)p.X); bw.Write((float)p.Y); bw.Write((float)p.Z);
            if (withNormals) { bw.Write(0f); bw.Write(0f); bw.Write(0f); }
            bw.Write(p.R); bw.Write(p.G); bw.Write(p.B);
        }
    }

    /// Reads the binary xyz + rgb clouds written by WritePoints (float xyz, optional float normals, uchar rgb).
    public static List<PlyPoint> ReadPoints(string path)
    {
        using var fs = File.OpenRead(path);
        var header = new List<string>();
        var line = new StringBuilder();
        while (true)
        {
            int b = fs.ReadByte();
            if (b < 0) throw new Exception($"{path}: truncated PLY header");
            if (b != '\n') { line.Append((char)b); continue; }
            string l = line.ToString().Trim(); line.Clear();
            header.Add(l);
            if (l == "end_header") break;
        }
        if (!header.Contains("format binary_little_endian 1.0")) throw new Exception($"{path}: only binary little-endian PLY is supported");
        int count = int.Parse(header.First(h => h.StartsWith("element vertex")).Split(' ')[2]);
        var props = header.Where(h => h.StartsWith("property ")).Select(h => h.Split(' ')).ToList();
        using var br = new BinaryReader(fs);
        var pts = new List<PlyPoint>(count);
        var v = new Dictionary<string, double>();
        for (int i = 0; i < count; i++)
        {
            foreach (var p in props)
                v[p[2]] = p[1] switch
                {
                    "float" => br.ReadSingle(),
                    "double" => br.ReadDouble(),
                    "uchar" => br.ReadByte(),
                    _ => throw new Exception($"{path}: unsupported PLY property type {p[1]}"),
                };
            pts.Add(new PlyPoint(v["x"], v["y"], v["z"],
                (byte)v.GetValueOrDefault("red", 128), (byte)v.GetValueOrDefault("green", 128), (byte)v.GetValueOrDefault("blue", 128)));
        }
        return pts;
    }
}
