using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Liquid Glass 的折射层：把卡片背后那一块背景取下来，按圆角矩形的 SDF 法线做逐像素位移，
/// 再补上边缘高光与菲涅耳衰减，最后交回一张可直接塞进 Image 的位图。
/// 参数命名与液态玻璃 shader 面板一一对应，改一个值就能看出区别。
/// 背景是静态的（壁纸/底图），所以只在尺寸或主题变化时重算，不进渲染循环。
/// </summary>
internal static class LauncherLiquidRefraction
{
    /// <summary>折射强度：1.0 是面板默认值，越大边缘弯得越狠。</summary>
    internal static double Displacement { get; set; } = 1.0;

    /// <summary>玻璃厚度（像素）：决定边缘那一圈“弯”有多宽。</summary>
    internal static double Thickness { get; set; } = 41;

    /// <summary>折射率，1.0 = 不变形，1.5 接近玻璃。</summary>
    internal static double Ior { get; set; } = 1.1;

    /// <summary>SDF 平滑半径，越大圆角处的法线过渡越软。</summary>
    internal static double SdfSmoothing { get; set; } = 20;

    /// <summary>法线强度：把 SDF 梯度放大，边缘弯折更明显。</summary>
    internal static double NormalStrength { get; set; } = 6.4;

    /// <summary>霜化模糊半径（0 = 关闭），只用少量采样点近似。</summary>
    internal static double FrostRadius { get; set; }

    /// <summary>边缘高光宽度（像素）。</summary>
    internal static double HighlightWidth { get; set; } = 3.5;

    /// <summary>
    /// 渲染一张折射后的背景切片。返回 null 表示这次取不到像素（离屏、尺寸为零、
    /// 或 XAML 还没合成完），调用方保留原来的亚克力底色即可。
    /// </summary>
    /// <param name="backdrop">要取样的元素，通常是玻璃控件所在的父容器。</param>
    /// <param name="bounds">控件在 <paramref name="backdrop"/> 坐标系里的位置。</param>
    /// <param name="radius">控件的圆角半径，和 XAML 里那个值保持一致。</param>
    /// <param name="tint">给折射结果叠的底色，null 表示不叠。</param>
    /// <param name="tintOpacity">底色强度，0..1。</param>
    internal static async Task<Microsoft.UI.Xaml.Media.ImageSource?> RenderAsync(
        FrameworkElement backdrop,
        Rect bounds,
        double radius,
        Color? tint,
        double tintOpacity)
    {
        if (bounds.Width < 4 || bounds.Height < 4)
            return null;

        RenderTargetBitmap snapshot = new();
        try
        {
            await snapshot.RenderAsync(backdrop);
        }
        catch
        {
            return null;
        }

        int snapWidth = snapshot.PixelWidth;
        int snapHeight = snapshot.PixelHeight;
        if (snapWidth <= 0 || snapHeight <= 0)
            return null;

        byte[] source = ReadBuffer(await snapshot.GetPixelsAsync());
        if (source.Length < snapWidth * snapHeight * 4)
            return null;

        double scale = backdrop.ActualWidth > 0 ? snapWidth / backdrop.ActualWidth : 1;
        int width = (int)Math.Round(bounds.Width * scale);
        int height = (int)Math.Round(bounds.Height * scale);
        if (width < 4 || height < 4)
            return null;

        int originX = (int)Math.Round(bounds.X * scale);
        int originY = (int)Math.Round(bounds.Y * scale);

        byte[] output = new byte[width * height * 4];
        Refract(source, snapWidth, snapHeight, originX, originY, width, height,
            radius * scale, tint, tintOpacity, output);

        using DataWriter writer = new();
        writer.WriteBytes(output);
        using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            writer.DetachBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);

        Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource result = new();
        await result.SetBitmapAsync(bitmap);
        return result;
    }

    private static void Refract(
        byte[] source, int sourceWidth, int sourceHeight,
        int originX, int originY, int width, int height,
        double radius, Color? tint, double tintOpacity,
        byte[] output)
    {
        double halfW = width / 2.0;
        double halfH = height / 2.0;
        double cornerRadius = Math.Min(radius, Math.Min(halfW, halfH));

        // 厚度换算成“边缘弯折带”的宽度：厚度越大，受影响的环越宽。
        double band = Math.Max(2, (Thickness / 41.0) * cornerRadius * 0.55);
        double displacement = Displacement * (Ior - 1.0) * 26.0;
        double smoothing = Math.Max(0.5, SdfSmoothing / 20.0);
        double highlight = Math.Max(0.5, HighlightWidth);
        int frost = (int)Math.Round(FrostRadius);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // 圆角矩形的有向距离场：内部为负，边缘为 0。
                double sdf = RoundedRectSdf(
                    x + 0.5 - halfW, y + 0.5 - halfH,
                    halfW - cornerRadius, halfH - cornerRadius, cornerRadius);

                double gx = RoundedRectSdf(x + 1.5 - halfW, y + 0.5 - halfH,
                    halfW - cornerRadius, halfH - cornerRadius, cornerRadius) - sdf;
                double gy = RoundedRectSdf(x + 0.5 - halfW, y + 1.5 - halfH,
                    halfW - cornerRadius, halfH - cornerRadius, cornerRadius) - sdf;
                double length = Math.Sqrt(gx * gx + gy * gy) + 1e-6;
                double nx = -gx / length;
                double ny = -gy / length;

                // 折射偏移：边缘处沿法线往外取样，越靠里偏移越小。
                double edge = Math.Clamp(-sdf / band, 0, 1);
                double push = edge * edge * displacement * NormalStrength * 0.16 * smoothing;
                double sx = originX + x + nx * push;
                double sy = originY + y + ny * push;

                double r = 0, g = 0, b = 0;
                int taps = frost > 0 ? 5 : 1;
                for (int i = 0; i < taps; i++)
                {
                    var (ox, oy) = taps == 1 ? (0.0, 0.0) : TapOffsets(i, frost);
                    Sample(source, sourceWidth, sourceHeight, sx + ox, sy + oy,
                        out double sr, out double sg, out double sb);
                    r += sr; g += sg; b += sb;
                }

                r /= taps; g /= taps; b /= taps;

                // 边缘高光：最外一圈加一道白色反光，模拟玻璃棱边。
                double rim = Math.Clamp(1 - (-sdf / (highlight * 3)), 0, 1);
                if (rim > 0 && sdf < 0)
                {
                    double boost = rim * rim * 0.42;
                    r += (255 - r) * boost;
                    g += (255 - g) * boost;
                    b += (255 - b) * boost;
                }

                double fresnel = 1 - Math.Clamp(edge * 0.35, 0, 0.35);
                r *= fresnel; g *= fresnel; b *= fresnel;

                if (tint is { } color && tintOpacity > 0)
                {
                    r = r * (1 - tintOpacity) + color.R * tintOpacity;
                    g = g * (1 - tintOpacity) + color.G * tintOpacity;
                    b = b * (1 - tintOpacity) + color.B * tintOpacity;
                }

                int index = (y * width + x) * 4;
                output[index + 0] = ClampToByte(b);
                output[index + 1] = ClampToByte(g);
                output[index + 2] = ClampToByte(r);
                output[index + 3] = 255;
            }
        }
    }

    private static (double X, double Y) TapOffsets(int index, int radius) => index switch
    {
        1 => (-radius, 0),
        2 => (radius, 0),
        3 => (0, -radius),
        _ => (0, radius),
    };

    private static double RoundedRectSdf(double x, double y, double innerHalfW, double innerHalfH, double radius)
    {
        double qx = Math.Abs(x) - innerHalfW;
        double qy = Math.Abs(y) - innerHalfH;
        double outside = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0));
        double inside = Math.Min(Math.Max(qx, qy), 0);
        return outside + inside - radius;
    }

    private static void Sample(byte[] source, int width, int height, double x, double y,
        out double r, out double g, out double b)
    {
        int ix = (int)Math.Clamp(x, 0, width - 1);
        int iy = (int)Math.Clamp(y, 0, height - 1);
        int index = (iy * width + ix) * 4;
        b = source[index + 0];
        g = source[index + 1];
        r = source[index + 2];
    }

    private static byte[] ReadBuffer(IBuffer buffer)
    {
        byte[] bytes = new byte[buffer.Length];
        using DataReader reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static byte ClampToByte(double value) => (byte)Math.Clamp(value, 0, 255);
}
