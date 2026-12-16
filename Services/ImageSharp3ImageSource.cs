using System;
using System.IO;
using MigraDocCore.DocumentObjectModel.MigraDoc.DocumentObjectModel.Shapes;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace AllenKerberAutoSupply.Services;

public sealed class ImageSharp3ImageSource<TPixel> : ImageSource
    where TPixel : unmanaged, IPixel<TPixel>
{
    protected override IImageSource FromBinaryImpl(string name, Func<byte[]> imageSource, int? quality = 75)
    {
        var image = Image.Load<TPixel>(imageSource());
        return CreateImageSource(name, image, quality);
    }

    protected override IImageSource FromFileImpl(string path, int? quality = 75)
    {
        var image = Image.Load<TPixel>(path);
        return CreateImageSource(path, image, quality);
    }

    protected override IImageSource FromStreamImpl(string name, Func<Stream> imageStream, int? quality = 75)
    {
        using var stream = imageStream();
        var image = Image.Load<TPixel>(stream);
        return CreateImageSource(name, image, quality);
    }

    private static IImageSource CreateImageSource(string name, Image<TPixel> image, int? quality)
    {
        return new DecodedImageSource(name, image, quality ?? 75, image.Metadata.DecodedImageFormat is PngFormat);
    }

    private sealed class DecodedImageSource : IImageSource
    {
        private readonly Image<TPixel> image;
        private readonly int quality;

        public DecodedImageSource(string name, Image<TPixel> image, int quality, bool transparent)
        {
            Name = name;
            this.image = image;
            this.quality = quality;
            Transparent = transparent;
        }

        public int Width => image.Width;
        public int Height => image.Height;
        public string Name { get; }
        public bool Transparent { get; }

        public void SaveAsJpeg(MemoryStream stream)
        {
            image.SaveAsJpeg(stream, new JpegEncoder { Quality = quality });
        }

        public void SaveAsPdfBitmap(MemoryStream stream)
        {
            image.Save(stream, new BmpEncoder { BitsPerPixel = BmpBitsPerPixel.Pixel32 });
        }
    }
}
