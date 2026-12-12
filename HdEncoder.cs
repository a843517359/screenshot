using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotBrowser
{
    public static class HdEncoder
    {
        private static readonly byte[] PngHeader = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static readonly byte[] PngEnd = { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 };
        private static readonly byte[] JpegHeader = { 255, 216, 255 };
        private static readonly byte[] JpegEnd = { 255, 217 };
        private static readonly uint[] PngCrcTable = BuildCrcTable();
        private static readonly Guid JpegEncoderClass = new Guid("1a34f5c1-4a5a-46dc-b644-1f4567e7a676");
        private static readonly Guid Bgr24 = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90c");

        public static void Encode(string png, string originalJpeg, Stream output)
        {
            if (output == null) throw new ArgumentNullException("output");
            if (!output.CanWrite) throw new ArgumentException("输出流不可写。", "output");

            using (var original = File.OpenRead(originalJpeg))
            using (var source = File.OpenRead(png))
            {
                CheckContainer(original, JpegHeader, JpegEnd, "原 JPEG");
                CheckContainer(source, PngHeader, PngEnd, "高清 PNG");
                CheckPngChunks(source);
                var originalFrame = new JpegBitmapDecoder(original, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames[0];
                var frame = new PngBitmapDecoder(source, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames[0];
                if (frame.PixelWidth < originalFrame.PixelWidth || frame.PixelHeight < originalFrame.PixelHeight)
                    throw new HdConflictException("高清 PNG 的分辨率低于原 JPEG。");
                if ((long)frame.PixelWidth * originalFrame.PixelHeight != (long)originalFrame.PixelWidth * frame.PixelHeight)
                    throw new HdConflictException("高清 PNG 与原 JPEG 的宽高比不一致。");
                // Check the locked, decoded inputs. A source may have changed
                // since matching, and HdReplace.Apply can also be called directly.
                if (!ImageMatch.SameFrames(frame, originalFrame))
                    throw new HdConflictException("高清 PNG 与原 JPEG 的画面不一致，已跳过。");

                BitmapSource pixels = frame;
                if (frame.ColorContexts != null && frame.ColorContexts.Count > 0)
                    pixels = new ColorConvertedBitmap(frame, frame.ColorContexts[0], new ColorContext(PixelFormats.Bgr24), PixelFormats.Bgr24);
                else if (frame.Format != PixelFormats.Bgr24)
                    pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
                WriteJpeg(pixels, output);
            }
        }

        private static void CheckContainer(Stream input, byte[] header, byte[] end, string kind)
        {
            if (input.Length < header.Length + end.Length)
                throw new InvalidDataException(kind + " 文件不完整。");
            foreach (byte expected in header)
                if (input.ReadByte() != expected) throw new InvalidDataException(kind + " 文件格式不符。");
            input.Position = input.Length - end.Length;
            foreach (byte expected in end)
                if (input.ReadByte() != expected) throw new InvalidDataException(kind + " 文件末尾无效。");
            input.Position = 0;
        }

        // WIC can return a partial image on an invalid IDAT chunk. Validate every PNG
        // chunk's CRC before an image is eligible to replace the user's Steam copy.
        private static void CheckPngChunks(Stream source)
        {
            source.Position = PngHeader.Length;
            var buffer = new byte[65536];
            while (source.Position < source.Length)
            {
                uint dataLength = ReadPngUInt32(source);
                long remaining = (long)dataLength + 4; // chunk type plus data
                if (remaining + 4 > source.Length - source.Position)
                    throw new InvalidDataException("高清 PNG 的数据块不完整。");
                uint crc = UInt32.MaxValue;
                while (remaining > 0)
                {
                    int read = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (read == 0) throw new EndOfStreamException("高清 PNG 数据意外结束。");
                    for (int i = 0; i < read; i++)
                        crc = PngCrcTable[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
                    remaining -= read;
                }
                if (~crc != ReadPngUInt32(source))
                    throw new InvalidDataException("高清 PNG 的数据校验失败。");
            }
            source.Position = 0;
        }

        private static uint ReadPngUInt32(Stream source)
        {
            uint result = 0;
            for (int i = 0; i < 4; i++)
            {
                int b = source.ReadByte();
                if (b < 0) throw new EndOfStreamException("高清 PNG 数据意外结束。");
                result = (result << 8) | (uint)b;
            }
            return result;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint crc = i;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320u;
                table[i] = crc;
            }
            return table;
        }

        private static void WriteJpeg(BitmapSource pixels, Stream output)
        {
            IStream encoded = null;
            IEncoder encoder = null;
            IFrame frame = null;
            IOptions options = null;
            try
            {
                CreateStreamOnHGlobal(IntPtr.Zero, true, out encoded);
                encoder = (IEncoder)Activator.CreateInstance(Type.GetTypeFromCLSID(JpegEncoderClass, true));
                encoder.Initialize(encoded, 2); // WICBitmapEncoderNoCache
                encoder.CreateNewFrame(out frame, out options);
                SetOption(options, "ImageQuality", 0.98f);
                SetOption(options, "JpegYCrCbSubsampling", (byte)3); // WICJpegYCrCbSubsampling444
                frame.Initialize(options);
                frame.SetSize(pixels.PixelWidth, pixels.PixelHeight);
                frame.SetResolution(pixels.DpiX, pixels.DpiY);
                Guid format = Bgr24;
                frame.SetPixelFormat(ref format);
                if (format != Bgr24) throw new InvalidDataException("系统 JPEG 编码器不支持 24 位 RGB。");

                int stride = checked(pixels.PixelWidth * 3);
                int rowsPerStrip = Math.Min(pixels.PixelHeight, Math.Max(1, (1024 * 1024) / stride));
                byte[] strip = new byte[checked(rowsPerStrip * stride)];
                for (int y = 0; y < pixels.PixelHeight; y += rowsPerStrip)
                {
                    int rows = Math.Min(rowsPerStrip, pixels.PixelHeight - y);
                    pixels.CopyPixels(new Int32Rect(0, y, pixels.PixelWidth, rows), strip, stride, 0);
                    frame.WritePixels(rows, stride, rows * stride, strip);
                }
                frame.Commit();
                encoder.Commit();

                // Stage the entire encode before touching the caller's destination.
                System.Runtime.InteropServices.ComTypes.STATSTG info;
                encoded.Stat(out info, 1);
                encoded.Seek(0, 0, IntPtr.Zero);
                byte[] buffer = new byte[65536];
                for (long remaining = info.cbSize; remaining > 0;)
                {
                    int count = (int)Math.Min((long)buffer.Length, remaining);
                    encoded.Read(buffer, count, IntPtr.Zero);
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
            }
            finally
            {
                if (options != null) Marshal.ReleaseComObject(options);
                if (frame != null) Marshal.ReleaseComObject(frame);
                if (encoder != null) Marshal.ReleaseComObject(encoder);
                if (encoded != null) Marshal.ReleaseComObject(encoded);
            }
        }

        private static void SetOption(IOptions options, string name, object value)
        {
            var property = new Property { Name = name };
            options.Write(1, ref property, ref value);
        }

        [DllImport("ole32.dll", PreserveSig = false)]
        private static extern void CreateStreamOnHGlobal(IntPtr memory,
            [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease, out IStream stream);

        // Declarations follow the native WIC vtable order. Only used slots take typed arguments.
        [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEncoder
        {
            void Initialize(IStream output, int cacheOption);
            void GetContainerFormat();
            void GetEncoderInfo();
            void SetColorContexts();
            void SetPalette();
            void SetThumbnail();
            void SetPreview();
            void CreateNewFrame(out IFrame frame, out IOptions options);
            void Commit();
        }

        [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFrame
        {
            void Initialize(IOptions options);
            void SetSize(int width, int height);
            void SetResolution(double dpiX, double dpiY);
            void SetPixelFormat(ref Guid format);
            void SetColorContexts();
            void SetPalette();
            void SetThumbnail();
            void WritePixels(int rows, int stride, int size, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
            void WriteSource();
            void Commit();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Property
        {
            public uint Type;
            public ushort VarType;
            public ushort ClipboardFormat;
            public uint Hint;
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            public Guid Class;
        }

        [ComImport, Guid("22f55882-280b-11d0-a8a9-00a0c90c2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOptions
        {
            void Read();
            void Write(int count, ref Property property, [MarshalAs(UnmanagedType.Struct)] ref object value);
        }
    }
}
