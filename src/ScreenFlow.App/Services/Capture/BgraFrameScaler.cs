using System.Runtime.InteropServices;

namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Fast multi-threaded bilinear BGRA frame scaler that fits a dynamically resized capture region
/// into the fixed encoder frame size while preserving aspect ratio (no squishing).
/// </summary>
public static class BgraFrameScaler
{
    public static unsafe byte[] FitToFrame(byte[] src, int srcW, int srcH, int srcStride, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH && srcStride == dstW * 4)
            return src;

        byte[] dst = new byte[dstW * dstH * 4];
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            return dst;

        double scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        int scaledW = Math.Max(1, (int)Math.Round(srcW * scale));
        int scaledH = Math.Max(1, (int)Math.Round(srcH * scale));
        int offsetX = (dstW - scaledW) / 2;
        int offsetY = (dstH - scaledH) / 2;

        // Precompute X sampling coordinates and 8-bit weights (0..256)
        int[] sx0 = new int[scaledW];
        int[] sx1 = new int[scaledW];
        int[] wx = new int[scaledW];
        double xRatio = (double)srcW / scaledW;
        for (int x = 0; x < scaledW; x++)
        {
            double fx = Math.Clamp((x + 0.5) * xRatio - 0.5, 0.0, srcW - 1);
            int x0 = (int)fx;
            int x1 = Math.Min(x0 + 1, srcW - 1);
            sx0[x] = x0;
            sx1[x] = x1;
            wx[x] = (int)Math.Round((fx - x0) * 256.0);
        }

        double yRatio = (double)srcH / scaledH;
        int dstStride = dstW * 4;

        var hSrc = GCHandle.Alloc(src, GCHandleType.Pinned);
        var hDst = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            nint pSrcAddr = hSrc.AddrOfPinnedObject();
            nint pDstAddr = hDst.AddrOfPinnedObject();

            if (scaledW == srcW && scaledH == srcH)
            {
                int copyBytes = srcW * 4;
                Parallel.For(0, scaledH, y =>
                {
                    byte* s = (byte*)pSrcAddr + y * srcStride;
                    byte* d = (byte*)pDstAddr + (offsetY + y) * dstStride + offsetX * 4;
                    Buffer.MemoryCopy(s, d, copyBytes, copyBytes);
                });
                return dst;
            }

            Parallel.For(0, scaledH, y =>
            {
                double fy = Math.Clamp((y + 0.5) * yRatio - 0.5, 0.0, srcH - 1);
                int y0 = (int)fy;
                int y1 = Math.Min(y0 + 1, srcH - 1);
                int wyVal = (int)Math.Round((fy - y0) * 256.0);
                int invWy = 256 - wyVal;

                byte* pSrc = (byte*)pSrcAddr;
                uint* srcRow0 = (uint*)(pSrc + y0 * srcStride);
                uint* srcRow1 = (uint*)(pSrc + y1 * srcStride);
                uint* dstRow = (uint*)((byte*)pDstAddr + (offsetY + y) * dstStride + offsetX * 4);

                for (int x = 0; x < scaledW; x++)
                {
                    int x0 = sx0[x];
                    int x1 = sx1[x];
                    int wxVal = wx[x];
                    int invWx = 256 - wxVal;

                    uint p00 = srcRow0[x0];
                    uint p10 = srcRow0[x1];
                    uint p01 = srcRow1[x0];
                    uint p11 = srcRow1[x1];

                    uint w00 = (uint)(invWx * invWy);
                    uint w10 = (uint)(wxVal * invWy);
                    uint w01 = (uint)(invWx * wyVal);
                    uint w11 = (uint)(wxVal * wyVal);

                    uint b = ((p00 & 0xFF) * w00 + (p10 & 0xFF) * w10 + (p01 & 0xFF) * w01 + (p11 & 0xFF) * w11 + 32768) >> 16;
                    uint g = (((p00 >> 8) & 0xFF) * w00 + ((p10 >> 8) & 0xFF) * w10 + ((p01 >> 8) & 0xFF) * w01 + ((p11 >> 8) & 0xFF) * w11 + 32768) >> 16;
                    uint r = (((p00 >> 16) & 0xFF) * w00 + ((p10 >> 16) & 0xFF) * w10 + ((p01 >> 16) & 0xFF) * w01 + ((p11 >> 16) & 0xFF) * w11 + 32768) >> 16;

                    dstRow[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            });
        }
        finally
        {
            hSrc.Free();
            hDst.Free();
        }

        return dst;
    }
}
