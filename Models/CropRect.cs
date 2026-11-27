namespace ClipGif.Models;

public readonly record struct CropRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public static CropRect Full(int sourceWidth, int sourceHeight)
        => new(0, 0, Math.Max(1, sourceWidth), Math.Max(1, sourceHeight));

    public bool IsFullFrame(int sourceWidth, int sourceHeight)
        => X == 0 && Y == 0 && Width == sourceWidth && Height == sourceHeight;

    public CropRect Clamp(int sourceWidth, int sourceHeight, int minSize = 32)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return new CropRect(0, 0, 1, 1);

        int effMinW = Math.Min(minSize, sourceWidth);
        int effMinH = Math.Min(minSize, sourceHeight);

        int w = Math.Clamp(Width, effMinW, sourceWidth);
        int h = Math.Clamp(Height, effMinH, sourceHeight);
        int x = Math.Clamp(X, 0, sourceWidth - w);
        int y = Math.Clamp(Y, 0, sourceHeight - h);

        return new CropRect(x, y, w, h);
    }
}
