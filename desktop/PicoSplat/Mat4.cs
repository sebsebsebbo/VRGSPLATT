namespace PicoSplat;

/// Row-major 4x4 double matrix: just what pose conversion needs.
public readonly struct Mat4
{
    public readonly double[] M; // 16, row-major

    public Mat4(double[] m) { M = m; }

    public double this[int r, int c] => M[r * 4 + c];

    public static Mat4 Identity => Diag(1, 1, 1, 1);

    public static Mat4 Diag(double a, double b, double c, double d) =>
        new(new double[] { a, 0, 0, 0, 0, b, 0, 0, 0, 0, c, 0, 0, 0, 0, d });

    /// Rigid transform from translation and unit quaternion (x, y, z, w).
    public static Mat4 FromPose(double[] t, double[] q)
    {
        double x = q[0], y = q[1], z = q[2], w = q[3];
        double n = Math.Sqrt(x * x + y * y + z * z + w * w);
        x /= n; y /= n; z /= n; w /= n;
        return new(new[]
        {
            1 - 2 * (y * y + z * z), 2 * (x * y - z * w),     2 * (x * z + y * w),     t[0],
            2 * (x * y + z * w),     1 - 2 * (x * x + z * z), 2 * (y * z - x * w),     t[1],
            2 * (x * z - y * w),     2 * (y * z + x * w),     1 - 2 * (x * x + y * y), t[2],
            0, 0, 0, 1,
        });
    }

    public static Mat4 operator *(Mat4 a, Mat4 b)
    {
        var r = new double[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                double s = 0;
                for (int k = 0; k < 4; k++) s += a[i, k] * b[k, j];
                r[i * 4 + j] = s;
            }
        return new(r);
    }

    /// Inverse of a rigid transform [R t; 0 1].
    public Mat4 InverseRigid()
    {
        var r = new double[16];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++) r[i * 4 + j] = this[j, i];
        for (int i = 0; i < 3; i++)
            r[i * 4 + 3] = -(r[i * 4 + 0] * this[0, 3] + r[i * 4 + 1] * this[1, 3] + r[i * 4 + 2] * this[2, 3]);
        r[15] = 1;
        return new(r);
    }

    public double[] Translation => new[] { this[0, 3], this[1, 3], this[2, 3] };

    /// Rotation angle (degrees) between the 3x3 blocks of two matrices.
    public static double RotationAngleDeg(Mat4 a, Mat4 b)
    {
        double trace = 0;
        for (int i = 0; i < 3; i++)
            for (int k = 0; k < 3; k++) trace += a[k, i] * b[k, i]; // trace(A^T B)
        double c = Math.Clamp((trace - 1) / 2, -1, 1);
        return Math.Acos(c) * 180 / Math.PI;
    }

    /// Quaternion (w, x, y, z) of the rotation block, for COLMAP.
    public double[] ToQuatWxyz()
    {
        double m00 = this[0, 0], m11 = this[1, 1], m22 = this[2, 2];
        double tr = m00 + m11 + m22, w, x, y, z;
        if (tr > 0)
        {
            double s = Math.Sqrt(tr + 1) * 2;
            w = 0.25 * s; x = (this[2, 1] - this[1, 2]) / s; y = (this[0, 2] - this[2, 0]) / s; z = (this[1, 0] - this[0, 1]) / s;
        }
        else if (m00 > m11 && m00 > m22)
        {
            double s = Math.Sqrt(1 + m00 - m11 - m22) * 2;
            w = (this[2, 1] - this[1, 2]) / s; x = 0.25 * s; y = (this[0, 1] + this[1, 0]) / s; z = (this[0, 2] + this[2, 0]) / s;
        }
        else if (m11 > m22)
        {
            double s = Math.Sqrt(1 + m11 - m00 - m22) * 2;
            w = (this[0, 2] - this[2, 0]) / s; x = (this[0, 1] + this[1, 0]) / s; y = 0.25 * s; z = (this[1, 2] + this[2, 1]) / s;
        }
        else
        {
            double s = Math.Sqrt(1 + m22 - m00 - m11) * 2;
            w = (this[1, 0] - this[0, 1]) / s; x = (this[0, 2] + this[2, 0]) / s; y = (this[1, 2] + this[2, 1]) / s; z = 0.25 * s;
        }
        return new[] { w, x, y, z };
    }

    public double[][] ToRows()
    {
        var m = M;
        return Enumerable.Range(0, 4).Select(r => m.Skip(r * 4).Take(4).ToArray()).ToArray();
    }

    public static Mat4 FromRows(double[][] rows) =>
        new(rows.SelectMany(r => r).ToArray());
}
