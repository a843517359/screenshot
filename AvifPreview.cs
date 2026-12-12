using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotBrowser
{
    internal static class AvifPreview
    {
        // Official libavif v1.4.2 Windows x64 decoder. Check the helper before launching it,
        // including when the running application was built in a versioned build directory.
        private const string DecoderHash = "A03664DDFFB9D847EB484AF6CEEFFCE96E03D641DA5C577D26662487DEE689F2";

        private static string Decoder()
        {
            string assembly = typeof(AvifPreview).Assembly.Location;
            string root = String.IsNullOrEmpty(assembly) ? Environment.CurrentDirectory : Path.GetDirectoryName(assembly);
            var dir = new DirectoryInfo(root);
            if (dir.Parent != null && dir.Parent.Parent != null && dir.Parent.Name == "build")
                root = dir.Parent.Parent.FullName;
            string exe = Path.Combine(root, "libavif", "avifdec.exe");
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(exe))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") == DecoderHash ? exe : null;
        }

        internal static BitmapImage Decode(string path, int width)
        {
            string temporary = Path.Combine(Path.GetTempPath(), "ShotBrowser-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                string decoder = Decoder();
                if (decoder == null || !FileActions.IsRegularFile(path)) return null;
                var start = new ProcessStartInfo(decoder) {
                    Arguments = "-j 2 -d 16 --png-compress 0 --size-limit 67108864 -- \"" +
                        Path.GetFullPath(path) + "\" \"" + temporary + "\"",
                    CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false,
                    RedirectStandardOutput = true
                };
                using (var process = Process.Start(start))
                {
                    // The normal decode prints CICP metadata. Drain the pipe while
                    // it runs so no extra --info pass or second AV1 decode is needed.
                    var output = process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(20000))
                    {
                        process.Kill();
                        process.WaitForExit();
                        return null;
                    }
                    if (process.ExitCode != 0) return null;
                    string info = output.GetAwaiter().GetResult();
                    if (Regex.IsMatch(info, @"(?m)^\s*\*\s*Color Primaries\s*:\s*9\s*$") &&
                        Regex.IsMatch(info, @"(?m)^\s*\*\s*Transfer Char\.\s*:\s*16\s*$"))
                        return HdrPreview.Read(temporary, width);
                }
                return PhotoReader.Decode(temporary, width);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (OutOfMemoryException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static class HdrPreview
        {
            // The two tables keep expensive transfer functions out of the per-pixel loop.
            private static readonly double[] Nits = new double[65536];
            private static readonly byte[] Srgb = new byte[65536];

            static HdrPreview()
            {
                // SMPTE ST 2084 inverse PQ, then the sRGB output transfer curve.
                const double m1 = 2610.0 / 16384, m2 = 2523.0 / 32;
                const double c1 = 3424.0 / 4096, c2 = 2413.0 / 128, c3 = 2392.0 / 128;
                for (int i = 0; i < Nits.Length; i++)
                {
                    double value = i / 65535.0;
                    double p = Math.Pow(value, 1.0 / m2);
                    Nits[i] = 10000 * Math.Pow(Math.Max(p - c1, 0) / (c2 - c3 * p), 1.0 / m1);
                    double encoded = value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1.0 / 2.4) - 0.055;
                    Srgb[i] = (byte)Math.Round(255 * encoded);
                }
            }

            internal static BitmapImage Read(string path, int width)
            {
                var source = new BitmapImage();
                using (var stream = File.OpenRead(path))
                {
                    source.BeginInit();
                    source.StreamSource = stream;
                    source.CacheOption = BitmapCacheOption.OnLoad;
                    source.CreateOptions = BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile;
                    if (width > 0) source.DecodePixelWidth = width;
                    source.EndInit();
                }
                bool alpha = source.Format == PixelFormats.Rgba64 || source.Format == PixelFormats.Bgra32;
                PixelFormat input = alpha ? PixelFormats.Rgba64 : PixelFormats.Rgb48;
                BitmapSource pixels = source;
                if (source.Format != input) pixels = new FormatConvertedBitmap(source, input, null, 0);
                int channels = alpha ? 4 : 3;
                int stride = pixels.PixelWidth * channels;
                var result = new WriteableBitmap(pixels.PixelWidth, pixels.PixelHeight, 96, 96,
                    alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr24, null);
                const int band = 32;
                var raw = new ushort[stride * band];
                var mapped = new byte[raw.Length];
                for (int y = 0; y < pixels.PixelHeight; y += band)
                {
                    var area = new Int32Rect(0, y, pixels.PixelWidth, Math.Min(band, pixels.PixelHeight - y));
                    pixels.CopyPixels(area, raw, stride * 2, 0);
                    for (int i = 0; i < area.Height * stride; i += channels)
                    {
                        double r = Nits[raw[i]], g = Nits[raw[i + 1]], b = Nits[raw[i + 2]];
                        // Linear BT.2020 to linear sRGB (both D65).
                        double red = Math.Max(0, 1.660491 * r - 0.587641 * g - 0.072850 * b);
                        double green = Math.Max(0, -0.124550 * r + 1.132900 * g - 0.008350 * b);
                        double blue = Math.Max(0, -0.018151 * r - 0.100579 * g + 1.118730 * b);
                        // Apply the same Reinhard shoulder to all three channels to
                        // preserve hue. A peak of 80 nits maps to half display light.
                        double scale = 65535.0 / (80 + Math.Max(red, Math.Max(green, blue)));
                        mapped[i] = Srgb[(int)(blue * scale + 0.5)];
                        mapped[i + 1] = Srgb[(int)(green * scale + 0.5)];
                        mapped[i + 2] = Srgb[(int)(red * scale + 0.5)];
                        if (alpha) mapped[i + 3] = (byte)(raw[i + 3] >> 8);
                    }
                    result.WritePixels(area, mapped, stride, 0);
                }

                // Keep the existing BitmapImage contract without a second temporary
                // file. Uncompressed BMP is fast for the usual opaque screenshots.
                BitmapEncoder encoder = alpha ? (BitmapEncoder)new PngBitmapEncoder() : new BmpBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(result));
                using (var memory = new MemoryStream())
                {
                    encoder.Save(memory);
                    memory.Position = 0;
                    var preview = new BitmapImage();
                    preview.BeginInit();
                    preview.StreamSource = memory;
                    preview.CacheOption = BitmapCacheOption.OnLoad;
                    preview.EndInit();
                    preview.Freeze();
                    return preview;
                }
            }
        }
    }
}
