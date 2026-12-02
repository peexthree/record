namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Fast BGRA frame scaler that fits a dynamically resized capture region into the fixed encoder frame size
/// while preserving aspect ratio (no squishing).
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

        fixed (byte* pSrcBase = src)
        fixed (byte* pDstBase = dst)
        {
            byte* pSrc = pSrcBase;
            byte* pDst = pDstBase;

            for (int y = 0; y < scaledH; y++)
            {
                int sy = Math.Clamp((int)((long)y * srcH / scaledH), 0, srcH - 1);
                uint* srcRow = (uint*)(pSrc + sy * srcStride);
                uint* dstRow = (uint*)(pDst + (offsetY + y) * dstW * 4 + offsetX * 4);

                for (int x = 0; x < scaledW; x++)
                {
                    int sx = Math.Clamp((int)((long)x * srcW / scaledW), 0, srcW - 1);
                    dstRow[x] = srcRow[sx];
                }
            }
        }

        return dst;
    }
}
