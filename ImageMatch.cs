using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotBrowser
{
    internal static class ImageMatch
    {
        // JPEG artefacts should largely disappear at this scale. Compare colour as
        // well as detail so even two otherwise featureless screens can differ.
        internal static bool SameScene(string first, string second)
        {
            try
            {
                var a = PhotoReader.Read(first, 96);
                var b = PhotoReader.Read(second, 96);
                return a != null && b != null && SameFrames(a, b);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is InvalidOperationException || ex is ArgumentException ||
                    ex is FormatException || ex is NotSupportedException || ex is OutOfMemoryException ||
                    ex is System.Runtime.InteropServices.COMException)) throw;
                return false;
            }
        }

        internal static bool SameFrames(BitmapSource a, BitmapSource b)
        {
            a = Sample(a);
            b = Sample(b);
            if (a.PixelHeight != b.PixelHeight || a.PixelWidth != b.PixelWidth || a.PixelHeight > 384) return false;
            byte[] left = Pixels(a), right = Pixels(b);
            int total = 0, large = 0;
            for (int i = 0; i < left.Length; i++)
            {
                int error = Math.Abs(left[i] - right[i]);
                total += error;
                if (error > 28) large++;
            }
            // Reject both scene-wide differences and concentrated changes.
            return total <= 5 * left.Length && large * 100 <= left.Length;
        }

        private static BitmapSource Sample(BitmapSource image)
        {
            if (image.PixelWidth == 96) return image;
            double scale = 96.0 / image.PixelWidth;
            return new TransformedBitmap(image, new ScaleTransform(scale, scale));
        }

        private static byte[] Pixels(BitmapSource image)
        {
            var converted = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
            int stride = converted.PixelWidth * 3;
            var data = new byte[stride * converted.PixelHeight];
            converted.CopyPixels(data, stride, 0);
            return data;
        }
    }
}
