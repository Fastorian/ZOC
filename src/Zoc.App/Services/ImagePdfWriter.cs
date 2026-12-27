using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zoc.App.Services;

/// <summary>
/// Minimal image-to-PDF writer: every image becomes one A4 page (landscape for wide
/// images), scaled to fit and centred. Images are embedded losslessly (FlateDecode),
/// so the result does not depend on LibreOffice being installed.
/// </summary>
public static class ImagePdfWriter
{
    private const double A4Width = 595.276;
    private const double A4Height = 841.891;
    private const double Margin = 18;

    public static void Write(
        IReadOnlyList<string> imagePaths,
        string outputPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (imagePaths.Count == 0)
        {
            throw new InvalidOperationException("Нечего объединять.");
        }

        var pages = new List<Page>(imagePaths.Count);
        for (var index = 0; index < imagePaths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = imagePaths[index];
            progress?.Report(index * 80.0 / imagePaths.Count);
            var image = LoadImage(path);
            pages.Add(image);
        }

        progress?.Report(90);
        var temp = outputPath + ".tmp";
        try
        {
            WritePdf(pages, temp);
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            File.Move(temp, outputPath);
            progress?.Report(100);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // Best effort.
            }

            throw;
        }
    }

    private static Page LoadImage(string path)
    {
        try
        {
            return LoadWithWpf(path);
        }
        catch (Exception)
        {
            return LoadWithFfmpeg(path);
        }
    }

    private static Page LoadWithWpf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var frame = BitmapFrame.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var oriented = ApplyOrientation(frame);
        var converted = new FormatConvertedBitmap(oriented, PixelFormats.Bgra32, null, 0);
        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        // Composite over white and convert BGRA to RGB.
        var rgb = new byte[width * height * 3];
        for (int source = 0, target = 0; source < pixels.Length; source += 4, target += 3)
        {
            var alpha = pixels[source + 3];
            var inverse = 255 - alpha;
            rgb[target] = (byte)((pixels[source + 2] * alpha + 255 * inverse) / 255);
            rgb[target + 1] = (byte)((pixels[source + 1] * alpha + 255 * inverse) / 255);
            rgb[target + 2] = (byte)((pixels[source] * alpha + 255 * inverse) / 255);
        }

        return new Page(width, height, Compress(rgb));
    }

    private static BitmapSource ApplyOrientation(BitmapFrame frame)
    {
        var orientation = 1;
        try
        {
            if (frame.Metadata is BitmapMetadata metadata
                && metadata.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                orientation = Convert.ToInt32(
                    metadata.GetQuery("/app1/ifd/{ushort=274}") ?? 1,
                    CultureInfo.InvariantCulture);
            }
        }
        catch (Exception)
        {
            orientation = 1;
        }

        return orientation switch
        {
            3 => new TransformedBitmap(frame, new RotateTransform(180)),
            6 => new TransformedBitmap(frame, new RotateTransform(90)),
            8 => new TransformedBitmap(frame, new RotateTransform(270)),
            _ => frame,
        };
    }

    private static Page LoadWithFfmpeg(string path)
    {
        var ffmpeg = ConverterToolLocator.Shared.Find(ConverterTool.Ffmpeg)
                     ?? throw new InvalidOperationException(
                         "Не удалось прочитать изображение. Установите FFmpeg в «Доп. программы».");
        var temp = Path.Combine(
            Path.GetTempPath(),
            "ZOC",
            "pdf-image-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[]
                     {
                         "-nostdin", "-y", "-hide_banner", "-loglevel", "error",
                         "-i", path, "-frames:v", "1", "-c:v", "png", temp,
                     })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)
                                ?? throw new InvalidOperationException("Не удалось запустить FFmpeg.");
            if (!process.WaitForExit(30000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Already exited.
                }

                throw new InvalidOperationException(
                    "Не удалось прочитать изображение за 30 секунд: " + Path.GetFileName(path));
            }

            if (process.ExitCode != 0 || !File.Exists(temp))
            {
                throw new InvalidOperationException(
                    "Не удалось прочитать изображение: " + Path.GetFileName(path));
            }

            return LoadWithWpf(temp);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }

    private static void WritePdf(IReadOnlyList<Page> pages, string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        var offsets = new List<long>();
        void BeginObject(int number)
        {
            offsets.Add(stream.Position);
            writer.Write(Encoding.ASCII.GetBytes($"{number} 0 obj\n"));
        }

        void EndObject() => writer.Write(Encoding.ASCII.GetBytes("endobj\n"));

        writer.Write(Encoding.ASCII.GetBytes("%PDF-1.4\n%"));
        writer.Write(new byte[] { 0xE2, 0xE3, 0xCF, 0xD3 });
        writer.Write(Encoding.ASCII.GetBytes("\n"));

        BeginObject(1);
        writer.Write(Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>\n"));
        EndObject();

        var kids = new StringBuilder();
        for (var index = 0; index < pages.Count; index++)
        {
            if (index > 0)
            {
                kids.Append(' ');
            }

            kids.Append(5 + index * 3).Append(" 0 R");
        }

        BeginObject(2);
        writer.Write(Encoding.ASCII.GetBytes(
            $"<< /Type /Pages /Count {pages.Count} /Kids [{kids}] >>\n"));
        EndObject();

        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            var imageObject = 3 + index * 3;
            var contentObject = 4 + index * 3;
            var pageObject = 5 + index * 3;
            var compressed = page.Data;
            BeginObject(imageObject);
            writer.Write(Encoding.ASCII.GetBytes(
                $"<< /Type /XObject /Subtype /Image /Width {page.Width} /Height {page.Height} "
                + $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode "
                + $"/Length {compressed.Length} >>\nstream\n"));
            writer.Write(compressed);
            writer.Write(Encoding.ASCII.GetBytes("\nendstream\n"));
            EndObject();

            var landscape = page.Width > page.Height;
            var pageWidth = landscape ? A4Height : A4Width;
            var pageHeight = landscape ? A4Width : A4Height;
            var scale = Math.Min(
                (pageWidth - Margin * 2) / page.Width,
                (pageHeight - Margin * 2) / page.Height);
            var drawWidth = page.Width * scale;
            var drawHeight = page.Height * scale;
            var x = (pageWidth - drawWidth) / 2;
            var y = (pageHeight - drawHeight) / 2;
            var content = string.Create(
                CultureInfo.InvariantCulture,
                $"q\n{drawWidth:0.###} 0 0 {drawHeight:0.###} {x:0.###} {y:0.###} cm\n/Im0 Do\nQ\n");
            var contentBytes = Encoding.ASCII.GetBytes(content);
            BeginObject(contentObject);
            writer.Write(Encoding.ASCII.GetBytes($"<< /Length {contentBytes.Length} >>\nstream\n"));
            writer.Write(contentBytes);
            writer.Write(Encoding.ASCII.GetBytes("\nendstream\n"));
            EndObject();

            BeginObject(pageObject);
            writer.Write(Encoding.ASCII.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWidth.ToString("0.###", CultureInfo.InvariantCulture)} "
                + $"{pageHeight.ToString("0.###", CultureInfo.InvariantCulture)}] "
                + $"/Resources << /XObject << /Im0 {imageObject} 0 R >> >> "
                + $"/Contents {contentObject} 0 R >>\n"));
            EndObject();
        }

        var xref = stream.Position;
        var total = offsets.Count + 1;
        writer.Write(Encoding.ASCII.GetBytes($"xref\n0 {total}\n"));
        writer.Write(Encoding.ASCII.GetBytes("0000000000 65535 f \n"));
        foreach (var offset in offsets)
        {
            writer.Write(Encoding.ASCII.GetBytes($"{offset:0000000000} 00000 n \n"));
        }

        writer.Write(Encoding.ASCII.GetBytes(
            $"trailer\n<< /Size {total} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    private sealed class Page
    {
        public Page(int width, int height, byte[] data)
        {
            Width = width;
            Height = height;
            Data = data;
        }

        public int Width { get; }

        public int Height { get; }

        public byte[] Data { get; }
    }
}
