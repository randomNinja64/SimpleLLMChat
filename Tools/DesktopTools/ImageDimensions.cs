using System;

/// <summary>
/// Pixel dimensions sent to the model, and their mapping to the original capture.
/// Use the actual rounded size on each axis so the encoder and pointer agree.
/// </summary>
internal struct ImageDimensions
{
    private const int MaxDimension = 2048;
    private readonly int originalWidth;
    private readonly int originalHeight;
    public readonly int Width;
    public readonly int Height;

    public ImageDimensions(int width, int height)
    {
        originalWidth = Width = width;
        originalHeight = Height = height;
        int longest = Math.Max(width, height);
        if (longest <= MaxDimension) return;

        double scale = (double)MaxDimension / longest;
        Width = Math.Max(1, (int)Math.Round(width * scale));
        Height = Math.Max(1, (int)Math.Round(height * scale));
    }

    public bool IsScaled { get { return Width != originalWidth || Height != originalHeight; } }

    public int ToOriginalX(int x) { return Map(x, Width, originalWidth); }
    public int ToOriginalY(int y) { return Map(y, Height, originalHeight); }
    public int ToImageX(int x) { return Map(x, originalWidth, Width); }
    public int ToImageY(int y) { return Map(y, originalHeight, Height); }

    private static int Map(int value, int from, int to)
    {
        if (from == to) return value;
        int mapped = (int)Math.Round(value * (double)to / from);
        // An in-bounds pixel may round to the far edge. Preserve offsets for
        // partially off-screen controls and exclusive rectangle boundaries.
        return value >= 0 && value < from ? Math.Min(mapped, to - 1) : mapped;
    }
}
