using System;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// The 16:9 picture Jellyfin shows for a studio, made from its logo: the logo whole, centred on a plain colour. Without a chosen
    /// colour: the one around the logo when the file is opaque, else dark under a light logo and light under a dark one.
    /// </summary>
    public static class StudioTile
    {
        public const int Width = 1280;
        public const int Height = 720;
        private static readonly SKColor Dark = new SKColor(0x16, 0x1b, 0x22);
        private static readonly SKColor Light = new SKColor(0xf4, 0xf5, 0xf7);

        /// <summary>"#rrggbb"</summary>
        public static bool TryParse(string color, out SKColor parsed)
        {
            parsed = default;
            var hex = color?.Trim();
            if (hex == null || hex.Length != 7 || hex[0] != '#' || !uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            {
                return false;
            }

            parsed = new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }

        /// <summary>PNG of the tile; null when the logo cannot be read</summary>
        public static byte[] Make(byte[] logo, string background, ILogger logger, string name, int width = Width)
        {
            try
            {
                using var bitmap = SKBitmap.Decode(logo);
                if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0)
                {
                    logger.LogWarning("🏢 [STUDIOS] ⚠️ The logo of '{Name}' cannot be read", name);
                    return null;
                }

                var (area, automatic) = Look(bitmap);
                var height = width * Height / Width;
                using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                surface.Canvas.Clear(TryParse(background, out var chosen) ? chosen : automatic);
                var scale = Math.Min(width * 0.7f / area.Width, height * 0.6f / area.Height);
                var (w, h) = (area.Width * scale, area.Height * scale);
                using var image = SKImage.FromBitmap(bitmap);
                surface.Canvas.DrawImage(image, area, SKRect.Create((width - w) / 2, (height - h) / 2, w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
                using var tile = surface.Snapshot();
                using var data = tile.Encode(SKEncodedImageFormat.Png, 100);
                return data.ToArray();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ The tile of '{Name}' could not be made", name);
                return null;
            }
        }

        /// <summary>The part of the file that holds something (transparent margins left out) and the colour that suits it</summary>
        private static (SKRect Area, SKColor Background) Look(SKBitmap bitmap)
        {
            int left = bitmap.Width, top = bitmap.Height, right = -1, bottom = -1;
            double luminance = 0, weight = 0;
            var opaque = true;
            var step = Math.Max(1, Math.Max(bitmap.Width, bitmap.Height) / 400);
            for (var y = 0; y < bitmap.Height; y += step)
            {
                for (var x = 0; x < bitmap.Width; x += step)
                {
                    var c = bitmap.GetPixel(x, y);
                    if (c.Alpha < 250) { opaque = false; }
                    if (c.Alpha < 16) { continue; }
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                    luminance += c.Alpha * (0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue);
                    weight += c.Alpha;
                }
            }

            var whole = SKRect.Create(bitmap.Width, bitmap.Height);
            if (opaque || right < 0)
            {
                return (whole, right < 0 ? Dark : bitmap.GetPixel(0, 0).WithAlpha(255));
            }

            var area = new SKRect(Math.Max(0, left - step), Math.Max(0, top - step), Math.Min(bitmap.Width, right + 1 + step), Math.Min(bitmap.Height, bottom + 1 + step));
            return (area, luminance / weight > 128 ? Dark : Light);
        }
    }
}
