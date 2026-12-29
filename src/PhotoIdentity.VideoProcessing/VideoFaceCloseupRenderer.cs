using System.Runtime.InteropServices;
using OpenCvSharp;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.VideoProcessing;

public sealed record VideoFaceCloseupBox(int X, int Y, int Width, int Height);
public sealed record VideoFaceCloseupJpeg(byte[] Bytes, int Width, int Height);

/// <summary>
/// Cuts one face, never enlarged, from the original's frame (#1076) or from a frame of the
/// playable version (#1068). Boxes are stored as fractions of the upright frame the face was
/// found in; the playable version is upright and only smaller, so they scale by the decoded
/// frame's own size. No client-supplied geometry.
/// </summary>
public static class VideoFaceCloseupRenderer
{
    public const int MaximumEncodedBytes = VideoFaceCloseupStore.MaximumBytes;
    private const int JpegQuality = 86;

    public static VideoFaceCloseupBox CalculateBox(
        int frameWidth, int frameHeight,
        double x, double y, double width, double height)
    {
        if (frameWidth is < 1 or > VideoFaceNativeFrameProfile.MaximumEdge ||
            frameHeight is < 1 or > VideoFaceNativeFrameProfile.MaximumEdge ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            !double.IsFinite(width) || !double.IsFinite(height) ||
            x < 0 || y < 0 || width <= 0 || height <= 0 ||
            x >= 1 || y >= 1 || x + width > 1.00001 ||
            y + height > 1.00001)
            throw new InvalidDataException("Untrusted face observation geometry.");

        int left = Math.Clamp((int)Math.Floor(x * frameWidth), 0, frameWidth - 1);
        int top = Math.Clamp((int)Math.Floor(y * frameHeight), 0, frameHeight - 1);
        int right = Math.Clamp((int)Math.Ceiling((x + width) * frameWidth),
            left + 1, frameWidth);
        int bottom = Math.Clamp((int)Math.Ceiling((y + height) * frameHeight),
            top + 1, frameHeight);

        // Some surroundings help to recognise a small face. Clamped to the frame.
        int padding = Math.Min(64, (int)Math.Round(
            Math.Min(right - left, bottom - top) * 0.30,
            MidpointRounding.AwayFromZero));
        left = Math.Max(0, left - padding);
        top = Math.Max(0, top - padding);
        right = Math.Min(frameWidth, right + padding);
        bottom = Math.Min(frameHeight, bottom + padding);
        return new(left, top, right - left, bottom - top);
    }

    public static VideoFaceCloseupJpeg Render(
        ImageFrame frame, int foundWidth, int foundHeight,
        double x, double y, double width, double height,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        token.ThrowIfCancellationRequested();
        VideoFaceNativeFrameProfile.ValidateDecodedImage(frame);
        // Other proportions mean another rotation or video, where the box is meaningless.
        double found = (double)foundWidth / foundHeight;
        double decoded = (double)frame.Size.Width / frame.Size.Height;
        if (!double.IsFinite(found) || found <= 0 || Math.Abs(decoded - found) / found > 0.03)
            throw new InvalidDataException(
                "The frame's proportions differ from the frame the face was found in.");

        VideoFaceCloseupBox box = CalculateBox(
            frame.Size.Width, frame.Size.Height, x, y, width, height);
        byte[] pixels = frame.ToArray();
        try
        {
            using Mat image = new(frame.Size.Height, frame.Size.Width, MatType.CV_8UC3);
            Marshal.Copy(pixels, 0, image.Data, pixels.Length);
            using Mat crop = new(image,
                new Rect(box.X, box.Y, box.Width, box.Height));
            token.ThrowIfCancellationRequested();
            Cv2.ImEncode(".jpg", crop, out byte[] encoded,
                new ImageEncodingParam(ImwriteFlags.JpegQuality, JpegQuality));
            if (encoded.Length is < 100 or > MaximumEncodedBytes)
                throw new InvalidDataException(
                    "The face closeup exceeds the bounded JPEG contract.");
            return new(encoded, box.Width, box.Height);
        }
        catch (OpenCVException)
        {
            throw new InvalidDataException(
                "The face closeup could not be rendered.");
        }
        finally
        {
            Array.Clear(pixels);
        }
    }
}
