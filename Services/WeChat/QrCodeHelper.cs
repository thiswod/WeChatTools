using System.Buffers.Binary;
using System.IO.Compression;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// 二维码解析与生成：解析用 Windows 自带的图片解码器取像素后交给 ZXing 识别，
/// 生成用 ZXing 编码后直接写出 PNG，不依赖 System.Drawing。
/// </summary>
public static class QrCodeHelper
{
    public static byte[] EncodePng(string text, int size = 320)
    {
        var writer = new QRCodeWriter();
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
            [EncodeHintType.MARGIN] = 2,
        };
        var matrix = writer.encode(text, BarcodeFormat.QR_CODE, size, size, hints);
        var width = matrix.Width;
        var height = matrix.Height;
        var gray = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                gray[y * width + x] = matrix[x, y] ? (byte)0 : (byte)255;
            }
        }
        return WritePng(gray, width, height);
    }

    public static string? Decode(string imagePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(imagePath);
            return DecodeAsync(bytes).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> DecodeAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var transform = new BitmapTransform();
        var maxDim = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        if (maxDim > 1600)
        {
            var scale = 1600.0 / maxDim;
            transform.ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale);
            transform.ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale);
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        var pixelData = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = pixelData.DetachPixelData();
        var width = (int)(transform.ScaledWidth > 0 ? transform.ScaledWidth : decoder.PixelWidth);
        var height = (int)(transform.ScaledHeight > 0 ? transform.ScaledHeight : decoder.PixelHeight);
        var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
            },
        };
        var result = reader.Decode(source);
        return result?.Text;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static byte[] WritePng(byte[] gray, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 0;
        WriteChunk(ms, "IHDR"u8.ToArray(), ihdr);
        using (var raw = new MemoryStream())
        {
            for (var y = 0; y < height; y++)
            {
                raw.WriteByte(0);
                raw.Write(gray, y * width, width);
            }
            using var comp = new MemoryStream();
            using (var z = new ZLibStream(comp, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw.GetBuffer(), 0, (int)raw.Length);
            WriteChunk(ms, "IDAT"u8.ToArray(), comp.ToArray());
        }
        WriteChunk(ms, "IEND"u8.ToArray(), []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, byte[] type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);
        var crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, Crc32(type, data));
        stream.Write(crcBytes);
    }
}
