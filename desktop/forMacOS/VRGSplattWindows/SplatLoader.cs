using System.Buffers.Binary;
using System.Text;

namespace VRGSplattWindows;

/// <summary>
/// Loads a static Gaussian splat file and packs it into the viewer's frame texture
/// (8 uint32 per splat: xyz float32, pad, 3 x packHalf2x16 covariance*4, rgba8), i.e. the same layout
/// export-4d-frames.py writes, so a static scene is played as a one-frame 4D model.
/// Supported: 3DGS / Brush / Nerfstudio .ply (f_dc, opacity, scale, rot), SuperSplat compressed .ply,
/// plain coloured point clouds (.ply with x y z [red green blue]) and antimatter15 .splat.
/// </summary>
sealed class SplatScene
{
    public int Count;
    public int TexHeight;
    public byte[] Texture = Array.Empty<byte>();
    public string Format = "";
    public string? UpHint;          // from a "Vertical axis" comment, if any
    public float[] Center = new float[3];
    public float Radius = 1;

    const float C0 = 0.28209479177387814f;
    uint[] tex = Array.Empty<uint>();

    public static SplatScene Load(string path, Action<double> progress)
    {
        var s = new SplatScene();
        if (Path.GetExtension(path).Equals(".splat", StringComparison.OrdinalIgnoreCase)) s.LoadSplat(path, progress);
        else s.LoadPly(path, progress);
        if (s.Count == 0) throw new InvalidDataException("The file contains no visible splats.");
        s.Finish();
        return s;
    }

    void Alloc(long upperBound)
    {
        if (upperBound > 16_000_000) throw new InvalidDataException($"{upperBound:N0} splats is more than the viewer's 16 million limit.");
        tex = new uint[((upperBound + 1023) / 1024) * 1024 * 8];
    }

    /// <summary>scale is linear, q = (w, x, y, z) unnormalised, rgb/a in 0..1 (a = opacity after sigmoid).</summary>
    void Add(float x, float y, float z, float sx, float sy, float sz, float qw, float qx, float qy, float qz, float r, float g, float b, float a)
    {
        if (!(a >= 1f / 255f) || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return;
        float qn = MathF.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
        if (qn < 1e-12f) { qw = 1; qx = qy = qz = 0; } else { qw /= qn; qx /= qn; qy /= qn; qz /= qn; }
        // R from quaternion, M = R * diag(s), Sigma = M M^T
        float r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy);
        float r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx);
        float r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy);
        float m00 = r00 * sx, m01 = r01 * sy, m02 = r02 * sz;
        float m10 = r10 * sx, m11 = r11 * sy, m12 = r12 * sz;
        float m20 = r20 * sx, m21 = r21 * sy, m22 = r22 * sz;
        float c00 = m00 * m00 + m01 * m01 + m02 * m02, c01 = m00 * m10 + m01 * m11 + m02 * m12, c02 = m00 * m20 + m01 * m21 + m02 * m22;
        float c11 = m10 * m10 + m11 * m11 + m12 * m12, c12 = m10 * m20 + m11 * m21 + m12 * m22, c22 = m20 * m20 + m21 * m21 + m22 * m22;

        int o = Count * 8;
        tex[o] = BitConverter.SingleToUInt32Bits(x);
        tex[o + 1] = BitConverter.SingleToUInt32Bits(y);
        tex[o + 2] = BitConverter.SingleToUInt32Bits(z);
        tex[o + 4] = H(c00) | H(c01) << 16;
        tex[o + 5] = H(c02) | H(c11) << 16;
        tex[o + 6] = H(c12) | H(c22) << 16;
        tex[o + 7] = U8(r) | U8(g) << 8 | U8(b) << 16 | U8(a) << 24;
        Count++;
    }

    static uint H(float c) => BitConverter.HalfToUInt16Bits((Half)Math.Clamp(c * 4f, -65000f, 65000f));
    static uint U8(float v) => (uint)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);
    static float Sigmoid(float v) => 1f / (1f + MathF.Exp(-v));

    void Finish()
    {
        TexHeight = (Count + 1023) / 1024;
        Texture = new byte[TexHeight * 1024 * 8 * 4];
        Buffer.BlockCopy(tex, 0, Texture, 0, Math.Min(tex.Length * 4, Texture.Length));

        // robust centre / size from a sample: per-axis median, 70th percentile distance
        int step = Math.Max(1, Count / 200_000);
        var xs = new List<float>(); var ys = new List<float>(); var zs = new List<float>();
        for (int i = 0; i < Count; i += step)
        {
            xs.Add(BitConverter.UInt32BitsToSingle(tex[i * 8]));
            ys.Add(BitConverter.UInt32BitsToSingle(tex[i * 8 + 1]));
            zs.Add(BitConverter.UInt32BitsToSingle(tex[i * 8 + 2]));
        }
        static float Median(List<float> l) { var a = l.ToArray(); Array.Sort(a); return a[a.Length / 2]; }
        Center = new[] { Median(xs), Median(ys), Median(zs) };
        var d = new float[xs.Count];
        for (int i = 0; i < d.Length; i++)
            d[i] = MathF.Sqrt((xs[i] - Center[0]) * (xs[i] - Center[0]) + (ys[i] - Center[1]) * (ys[i] - Center[1]) + (zs[i] - Center[2]) * (zs[i] - Center[2]));
        Array.Sort(d);
        Radius = Math.Max(1e-3f, d[(int)(d.Length * 0.7)]);
        tex = Array.Empty<uint>();
    }

    // ------------------------------------------------------------------ .splat (antimatter15): 32 bytes per splat
    void LoadSplat(string path, Action<double> progress)
    {
        Format = "SPLAT";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long n = fs.Length / 32;
        Alloc(n);
        var buf = new byte[32 * 65536];
        long done = 0;
        while (done < n)
        {
            int k = (int)Math.Min(65536, n - done);
            fs.ReadExactly(buf, 0, k * 32);
            for (int i = 0; i < k; i++)
            {
                var r = buf.AsSpan(i * 32, 32);
                static float F(ReadOnlySpan<byte> r, int o) => BinaryPrimitives.ReadSingleLittleEndian(r.Slice(o));
                static float Q(ReadOnlySpan<byte> r, int o) => (r[o] - 128) / 128f;
                Add(F(r, 0), F(r, 4), F(r, 8), F(r, 12), F(r, 16), F(r, 20), Q(r, 28), Q(r, 29), Q(r, 30), Q(r, 31),
                    r[24] / 255f, r[25] / 255f, r[26] / 255f, r[27] / 255f);
            }
            done += k;
            progress((double)done / n);
        }
    }

    // ------------------------------------------------------------------ .ply
    sealed record Prop(string Name, string Type, int Offset, bool IsList);
    sealed class Element { public string Name = ""; public long Count; public List<Prop> Props = new(); public int Stride; public bool HasList; }

    static int TypeSize(string t) => t switch
    {
        "char" or "int8" or "uchar" or "uint8" => 1,
        "short" or "int16" or "ushort" or "uint16" => 2,
        "int" or "int32" or "uint" or "uint32" or "float" or "float32" => 4,
        "double" or "float64" => 8,
        _ => throw new InvalidDataException($"Unknown PLY property type '{t}'"),
    };

    static double Read(ReadOnlySpan<byte> rec, Prop p) => p.Type switch
    {
        "float" or "float32" => BinaryPrimitives.ReadSingleLittleEndian(rec.Slice(p.Offset)),
        "double" or "float64" => BinaryPrimitives.ReadDoubleLittleEndian(rec.Slice(p.Offset)),
        "uchar" or "uint8" => rec[p.Offset],
        "char" or "int8" => (sbyte)rec[p.Offset],
        "short" or "int16" => BinaryPrimitives.ReadInt16LittleEndian(rec.Slice(p.Offset)),
        "ushort" or "uint16" => BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(p.Offset)),
        "int" or "int32" => BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(p.Offset)),
        _ => BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(p.Offset)),
    };

    void LoadPly(string path, Action<double> progress)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        // ---- header
        var header = new StringBuilder();
        var line = new StringBuilder();
        var elements = new List<Element>();
        string format = "";
        while (true)
        {
            int c = fs.ReadByte();
            if (c < 0) throw new InvalidDataException("Not a PLY file (no end_header).");
            if (c != '\n') { if (c != '\r') line.Append((char)c); if (line.Length > 4096) throw new InvalidDataException("Not a PLY file."); continue; }
            var l = line.ToString().Trim(); line.Clear();
            if (header.Length == 0 && l != "ply") throw new InvalidDataException("Not a PLY file.");
            header.AppendLine(l);
            var w = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length == 0) continue;
            if (w[0] == "end_header") break;
            if (w[0] == "format") format = w.Length > 1 ? w[1] : "";
            else if (w[0] == "comment" && l.Contains("Vertical axis:", StringComparison.OrdinalIgnoreCase))
                UpHint = l[(l.IndexOf(':') + 1)..].Trim().ToLowerInvariant();
            else if (w[0] == "element" && w.Length >= 3) elements.Add(new Element { Name = w[1], Count = long.Parse(w[2]) });
            else if (w[0] == "property" && elements.Count > 0)
            {
                var e = elements[^1];
                if (w.Length >= 2 && w[1] == "list") { e.HasList = true; e.Props.Add(new Prop(w[^1], w[3], -1, true)); }
                else if (w.Length >= 3) { e.Props.Add(new Prop(w[2], w[1], e.Stride, false)); e.Stride += TypeSize(w[1]); }
            }
        }
        if (format != "binary_little_endian")
            throw new InvalidDataException($"PLY format '{format}' is not supported (only binary_little_endian).");

        var vertex = elements.FirstOrDefault(e => e.Name == "vertex") ?? throw new InvalidDataException("PLY has no vertex element.");
        var chunk = elements.FirstOrDefault(e => e.Name == "chunk");
        bool compressed = chunk != null && vertex.Props.Any(p => p.Name == "packed_position");
        float[]? chunks = null;
        Dictionary<string, int>? ci = null;
        Alloc(vertex.Count);

        foreach (var e in elements)
        {
            if (e == vertex || (compressed && e == chunk))
            {
                if (e.HasList) throw new InvalidDataException($"PLY element '{e.Name}' has list properties.");
                if (e == chunk)
                {
                    ci = e.Props.Select((p, i) => (p.Name, i)).ToDictionary(t => t.Name, t => t.i);
                    chunks = new float[e.Count * e.Props.Count];
                    var rec = new byte[e.Stride];
                    for (long i = 0; i < e.Count; i++)
                    {
                        fs.ReadExactly(rec);
                        for (int j = 0; j < e.Props.Count; j++) chunks[i * e.Props.Count + j] = (float)Read(rec, e.Props[j]);
                    }
                }
                else if (compressed) { ReadCompressed(fs, e, chunks!, ci!, chunk!.Props.Count, progress); Format = "COMPRESSED PLY"; }
                else ReadStandard(fs, e, progress);
                if (e == vertex && (!compressed || chunks != null)) return;
            }
            else
            {
                if (e.HasList) throw new InvalidDataException($"PLY element '{e.Name}' (with list properties) comes before the vertices.");
                fs.Seek(e.Count * e.Stride, SeekOrigin.Current);
            }
        }
    }

    void ReadStandard(FileStream fs, Element e, Action<double> progress)
    {
        Prop? P(string n) => e.Props.FirstOrDefault(p => p.Name == n);
        Prop px = P("x") ?? throw new InvalidDataException("PLY vertices have no x/y/z."), py = P("y")!, pz = P("z")!;
        Prop? dc0 = P("f_dc_0"), dc1 = P("f_dc_1"), dc2 = P("f_dc_2");
        Prop? red = P("red") ?? P("r"), green = P("green") ?? P("g"), blue = P("blue") ?? P("b");
        Prop? op = P("opacity"), alpha = P("alpha");
        Prop? s0 = P("scale_0"), s1 = P("scale_1"), s2 = P("scale_2");
        Prop? q0 = P("rot_0"), q1 = P("rot_1"), q2 = P("rot_2"), q3 = P("rot_3");
        bool gaussian = s0 != null && s1 != null && s2 != null;
        Format = gaussian ? "3DGS PLY" : "POINT CLOUD";
        float colorScale = red != null && (red.Type is "float" or "float32" or "double" or "float64") ? 1f : 1f / 255f;

        // plain point clouds: isotropic splats sized from the bounding box and point count
        float pointSize = 0;
        long n = e.Count;
        var buf = new byte[(long)e.Stride * Math.Min(n, 65536)];
        long start = fs.Position;
        if (!gaussian)
        {
            float lo0 = float.MaxValue, lo1 = float.MaxValue, lo2 = float.MaxValue, hi0 = float.MinValue, hi1 = float.MinValue, hi2 = float.MinValue;
            for (long done = 0; done < n;)
            {
                int k = (int)Math.Min(65536, n - done);
                fs.ReadExactly(buf, 0, k * e.Stride);
                for (int i = 0; i < k; i++)
                {
                    var r = buf.AsSpan(i * e.Stride, e.Stride);
                    float x = (float)Read(r, px), y = (float)Read(r, py), z = (float)Read(r, pz);
                    lo0 = Math.Min(lo0, x); lo1 = Math.Min(lo1, y); lo2 = Math.Min(lo2, z);
                    hi0 = Math.Max(hi0, x); hi1 = Math.Max(hi1, y); hi2 = Math.Max(hi2, z);
                }
                done += k;
            }
            float diag = MathF.Sqrt((hi0 - lo0) * (hi0 - lo0) + (hi1 - lo1) * (hi1 - lo1) + (hi2 - lo2) * (hi2 - lo2));
            pointSize = Math.Max(1e-5f, diag / MathF.Sqrt(Math.Max(1, n)) * 0.35f);
            fs.Position = start;
        }

        for (long done = 0; done < n;)
        {
            int k = (int)Math.Min(65536, n - done);
            fs.ReadExactly(buf, 0, k * e.Stride);
            for (int i = 0; i < k; i++)
            {
                var r = buf.AsSpan(i * e.Stride, e.Stride);
                float x = (float)Read(r, px), y = (float)Read(r, py), z = (float)Read(r, pz);
                float cr = 1, cg = 1, cb = 1;
                if (dc0 != null && dc1 != null && dc2 != null)
                {
                    cr = 0.5f + C0 * (float)Read(r, dc0); cg = 0.5f + C0 * (float)Read(r, dc1); cb = 0.5f + C0 * (float)Read(r, dc2);
                }
                else if (red != null && green != null && blue != null)
                {
                    cr = (float)Read(r, red) * colorScale; cg = (float)Read(r, green) * colorScale; cb = (float)Read(r, blue) * colorScale;
                }
                float a = op != null ? Sigmoid((float)Read(r, op)) : alpha != null ? (float)Read(r, alpha) * colorScale : 1f;
                float sx = pointSize, sy = pointSize, sz = pointSize;
                if (gaussian) { sx = MathF.Exp((float)Read(r, s0!)); sy = MathF.Exp((float)Read(r, s1!)); sz = MathF.Exp((float)Read(r, s2!)); }
                float qw = 1, qx = 0, qy = 0, qz = 0;
                if (q0 != null && q1 != null && q2 != null && q3 != null)
                {
                    qw = (float)Read(r, q0); qx = (float)Read(r, q1); qy = (float)Read(r, q2); qz = (float)Read(r, q3);
                }
                Add(x, y, z, sx, sy, sz, qw, qx, qy, qz, Math.Clamp(cr, 0, 1), Math.Clamp(cg, 0, 1), Math.Clamp(cb, 0, 1), a);
            }
            done += k;
            progress((double)done / n);
        }
    }

    /// <summary>SuperSplat / PlayCanvas compressed PLY: 256 splats per chunk, positions and scales quantised in the chunk's box.</summary>
    void ReadCompressed(FileStream fs, Element e, float[] chunks, Dictionary<string, int> ci, int nc, Action<double> progress)
    {
        Prop P(string n) => e.Props.FirstOrDefault(p => p.Name == n) ?? throw new InvalidDataException($"Compressed PLY is missing {n}.");
        Prop pp = P("packed_position"), pr = P("packed_rotation"), ps = P("packed_scale"), pc = P("packed_color");
        int Ci(string n) => ci.TryGetValue(n, out var i) ? i : throw new InvalidDataException($"Compressed PLY chunk is missing {n}.");
        int mnx = Ci("min_x"), mny = Ci("min_y"), mnz = Ci("min_z"), mxx = Ci("max_x"), mxy = Ci("max_y"), mxz = Ci("max_z");
        int msx = Ci("min_scale_x"), msy = Ci("min_scale_y"), msz = Ci("min_scale_z"), xsx = Ci("max_scale_x"), xsy = Ci("max_scale_y"), xsz = Ci("max_scale_z");
        bool chunkColor = ci.ContainsKey("min_r");
        int mnr = chunkColor ? ci["min_r"] : 0, mng = chunkColor ? ci["min_g"] : 0, mnb = chunkColor ? ci["min_b"] : 0;
        int mxr = chunkColor ? ci["max_r"] : 0, mxg = chunkColor ? ci["max_g"] : 0, mxb = chunkColor ? ci["max_b"] : 0;

        static float Un(uint v, int bits) => (v & ((1u << bits) - 1)) / (float)((1u << bits) - 1);
        static float Lerp(float a, float b, float t) => a + (b - a) * t;
        const float Sqrt2 = 1.41421356f;

        long n = e.Count;
        var buf = new byte[(long)e.Stride * Math.Min(n, 65536)];
        Span<float> q = stackalloc float[4], rest = stackalloc float[3];
        for (long done = 0; done < n;)
        {
            int k = (int)Math.Min(65536, n - done);
            fs.ReadExactly(buf, 0, k * e.Stride);
            for (int i = 0; i < k; i++)
            {
                var r = buf.AsSpan(i * e.Stride, e.Stride);
                long c = ((done + i) / 256) * nc;
                if (c + nc > chunks.Length) continue;
                float Ch(int j) => chunks[c + j];
                uint vp = (uint)Read(r, pp), vr = (uint)Read(r, pr), vs = (uint)Read(r, ps), vc = (uint)Read(r, pc);
                float x = Lerp(Ch(mnx), Ch(mxx), Un(vp >> 21, 11)), y = Lerp(Ch(mny), Ch(mxy), Un(vp >> 11, 10)), z = Lerp(Ch(mnz), Ch(mxz), Un(vp, 11));
                float sx = MathF.Exp(Lerp(Ch(msx), Ch(xsx), Un(vs >> 21, 11)));
                float sy = MathF.Exp(Lerp(Ch(msy), Ch(xsy), Un(vs >> 11, 10)));
                float sz = MathF.Exp(Lerp(Ch(msz), Ch(xsz), Un(vs, 11)));
                // rotation: 2-bit index of the largest component of (x, y, z, w), then the other three at 10 bits
                float a0 = (Un(vr >> 20, 10) - 0.5f) * Sqrt2, a1 = (Un(vr >> 10, 10) - 0.5f) * Sqrt2, a2 = (Un(vr, 10) - 0.5f) * Sqrt2;
                float m = MathF.Sqrt(Math.Max(0, 1 - (a0 * a0 + a1 * a1 + a2 * a2)));
                int largest = (int)(vr >> 30), j2 = 0;
                rest[0] = a0; rest[1] = a1; rest[2] = a2;
                for (int t = 0; t < 4; t++) q[t] = t == largest ? m : rest[j2++];
                float cr = Un(vc >> 24, 8), cg = Un(vc >> 16, 8), cb = Un(vc >> 8, 8), ca = Un(vc, 8);
                if (chunkColor) { cr = Lerp(Ch(mnr), Ch(mxr), cr); cg = Lerp(Ch(mng), Ch(mxg), cg); cb = Lerp(Ch(mnb), Ch(mxb), cb); }
                Add(x, y, z, sx, sy, sz, q[3], q[0], q[1], q[2], Math.Clamp(cr, 0, 1), Math.Clamp(cg, 0, 1), Math.Clamp(cb, 0, 1), ca);
            }
            done += k;
            progress((double)done / n);
        }
    }
}
