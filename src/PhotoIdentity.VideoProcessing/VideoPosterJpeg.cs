namespace PhotoIdentity.VideoProcessing;

/// <summary>Bounded JPEG header check for generated video posters.</summary>
public static class VideoPosterJpeg
{
    private const long MaximumPosterBytes = 8L * 1024 * 1024;

    public static (int Width, int Height) ReadJpegDimensions(string file)
    {
        using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 100 or > MaximumPosterBytes ||
            stream.ReadByte() != 0xff || stream.ReadByte() != 0xd8)
            throw new InvalidDataException("Poster is not a bounded JPEG.");
        while (stream.Position + 4 <= stream.Length)
        {
            if (stream.ReadByte() != 0xff)
                throw new InvalidDataException("Malformed JPEG segment prefix.");
            int marker;
            do marker = stream.ReadByte(); while (marker == 0xff);
            if (marker is < 0 or 0xd9 or 0xda) break;
            if (marker is 0x01 or >= 0xd0 and <= 0xd7) continue;
            int hi = stream.ReadByte(), lo = stream.ReadByte();
            int len = (hi << 8) | lo;
            if (len < 2 || stream.Position + len - 2 > stream.Length)
                throw new InvalidDataException("Invalid JPEG segment length.");
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (len < 7 || stream.ReadByte() != 8)
                    throw new InvalidDataException("Unsupported JPEG frame.");
                int h = (stream.ReadByte() << 8) | stream.ReadByte();
                int w = (stream.ReadByte() << 8) | stream.ReadByte();
                if (w is < 1 or > 1280 || h is < 1 or > 1280)
                    throw new InvalidDataException("Poster dimensions exceed the profile.");
                return (w, h);
            }
            stream.Seek(len - 2, SeekOrigin.Current);
        }
        throw new InvalidDataException("JPEG dimensions could not be verified.");
    }
}
