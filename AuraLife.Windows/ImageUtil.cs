using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AuraLife.Windows;

internal static class ImageUtil
{
    // Freeze 后才能跨线程用（后台线程解码）
    public static BitmapImage? ToImage(byte[] bytes)
    {
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    public static BitmapImage? FromBase64(string b64)
    {
        try { return ToImage(Convert.FromBase64String(b64)); }
        catch { return null; }
    }

    // GIF 走原生自动播放（不 Freeze、OnDemand、stream 保活），非 GIF 走静态解码
    public static BitmapImage? ToImageOrGif(byte[] bytes)
    {
        if (!IsGif(bytes)) return ToImage(bytes);
        try
        {
            var ms = new MemoryStream(bytes); // stream 必须保活：BitmapImage 不持有引用
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnDemand; // 不用 OnLoad：会固化第一帧
            img.StreamSource = ms;
            img.EndInit();
            // 不 Freeze（会停动画）；弱表保活 stream，随 BitmapImage 释放
            _gifStreams.Add(img, ms);
            return img;
        }
        catch { return null; }
    }

    internal static bool IsGif(byte[] bytes) =>
        bytes is { Length: >= 3 } && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F';

    private static readonly ConditionalWeakTable<BitmapSource, MemoryStream> _gifStreams = new();

    // 长边压到 1600；png 保透明，其余转 jpeg q85
    public static (string Base64, string Mime) Prepare(string path, int maxSide = 1600)
    {
        using var fs = File.OpenRead(path);
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource src = dec.Frames[0];
        var longSide = Math.Max(src.PixelWidth, src.PixelHeight);
        if (longSide > maxSide)
        {
            var k = (double)maxSide / longSide;
            src = new TransformedBitmap(src, new ScaleTransform(k, k));
        }

        var png = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        BitmapEncoder enc = png ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 85 };
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return (Convert.ToBase64String(ms.ToArray()), png ? "image/png" : "image/jpeg");
    }
}
