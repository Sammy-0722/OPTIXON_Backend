using System.Runtime.InteropServices;
using OpenCvSharp;

namespace AIManagement.Api.services;

internal static class MatUtil
{
    /// <summary>Copies a Mat's raw pixel bytes into a managed array (row-major, interleaved channels).</summary>
    public static byte[] ToByteArray(Mat m)
    {
        Mat src = m.IsContinuous() ? m : m.Clone();
        try
        {
            var buf = new byte[checked((int)(src.Total() * src.ElemSize()))];
            Marshal.Copy(src.Data, buf, 0, buf.Length);
            return buf;
        }
        finally
        {
            if (!ReferenceEquals(src, m)) src.Dispose();
        }
    }
}
