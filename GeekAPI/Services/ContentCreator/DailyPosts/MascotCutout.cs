using ImageMagick;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>The robot as a daily graphic draws it: a PNG trimmed to the robot, its size, and how much starburst was taken out of it.</summary>
public sealed record MascotArt(byte[] Png, int Width, int Height, int RemovedPixels)
{
    /// <summary>Width over height, for laying the robot out at a given height.</summary>
    public double Aspect => Height == 0 ? 1 : Width / (double)Height;
}

/// <summary>
/// Makes the robot drawn on a daily graphic from Jeff's robot art (Jeff, 8 Dec 2026: one starburst, the renderer's, on the left with the
/// words, and the robot standing on its own on the right). His art in the Media Library (robot-starburst.webp) is the robot beside a flat
/// burnt orange starburst with nothing in it, on a transparent ground with wide empty margins. No art of the robot alone exists, so the
/// starburst is taken out here: the largest connected area of flat orange (#C83803 and its kin) becomes transparent, with the soft edge
/// round it, and the robot, its laptop and its red antenna ring are kept. Then the art is cut to what is left, with a small margin, so the
/// robot can be drawn large. Art with no transparency (GeekAPI's own robot-cartoon.jpg) is drawn as it is.
/// </summary>
public static class MascotCutout
{
    /// <summary>The share of the art's visible pixels the orange area must be to be taken as the starburst, not a detail of the robot.</summary>
    public const double MinStarburstShare = 0.05;

    /// <summary>The margin kept round the trimmed art, as a share of its larger side.</summary>
    public const double Padding = 0.02;

    /// <summary>The alpha under which a pixel counts as empty ground.</summary>
    private const byte Empty = 24;

    public static MascotArt Prepare(byte[] art)
    {
        ArgumentNullException.ThrowIfNull(art);
        using var image = new MagickImage(art);
        if (!image.HasAlpha) return new MascotArt(art, (int)image.Width, (int)image.Height, 0);

        int width = (int)image.Width, height = (int)image.Height;
        byte[] rgba;
        using (var pixels = image.GetPixelsUnsafe())
            rgba = pixels.ToByteArray(PixelMapping.RGBA) ?? throw new InvalidOperationException("The robot's pixels could not be read.");

        var removed = RemoveStarburst(rgba, width, height);
        var (left, top, right, bottom) = Bounds(rgba, width, height);
        if (right < left || bottom < top) throw new InvalidOperationException("The robot art is empty once its starburst is taken out.");

        var pad = (int)Math.Ceiling(Math.Max(right - left + 1, bottom - top + 1) * Padding);
        left = Math.Max(0, left - pad);
        top = Math.Max(0, top - pad);
        right = Math.Min(width - 1, right + pad);
        bottom = Math.Min(height - 1, bottom + pad);

        using var cut = new MagickImage(rgba, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGBA));
        cut.Crop(new MagickGeometry(left, top, (uint)(right - left + 1), (uint)(bottom - top + 1)));
        cut.ResetPage();
        return new MascotArt(cut.ToByteArray(MagickFormat.Png), right - left + 1, bottom - top + 1, removed);
    }

    /// <summary>Whether a pixel is the starburst's flat burnt orange: a strong, bright orange, never the robot's red ring or its greys.</summary>
    internal static bool IsStarburstOrange(byte r, byte g, byte b, byte a)
    {
        if (a < 40 || r < 120) return false;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        if (max == 0 || (max - min) / (double)max < 0.65) return false;
        if (max != r || g < b) return false;
        var hue = 60.0 * (g - b) / (max - min);
        return hue is >= 5 and <= 35;
    }

    /// <summary>A soft edge pixel of the starburst: reddish orange blended into the ground, next to the starburst.</summary>
    private static bool IsFringe(byte r, byte g, byte b) => r > 90 && r > g * 1.35 && r > b * 1.35 && g >= b;

    /// <summary>
    /// Makes the largest connected area of starburst orange transparent, with its soft edge, when it is large enough to be the starburst;
    /// answers how many pixels were taken out (none when there is no such area).
    /// </summary>
    internal static int RemoveStarburst(byte[] rgba, int width, int height)
    {
        var count = width * height;
        var label = new int[count];
        var visible = 0;
        for (var i = 0; i < count; i++) if (rgba[i * 4 + 3] >= Empty) visible++;

        int best = 0, bestSize = 0, next = 0;
        var stack = new Stack<int>();
        for (var i = 0; i < count; i++)
        {
            if (label[i] != 0 || !IsStarburstOrange(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3])) continue;
            var id = ++next;
            var size = 0;
            label[i] = id;
            stack.Push(i);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                size++;
                int x = p % width, y = p / width;
                Visit(x - 1, y); Visit(x + 1, y); Visit(x, y - 1); Visit(x, y + 1);
            }

            if (size > bestSize) (best, bestSize) = (id, size);

            void Visit(int x, int y)
            {
                if (x < 0 || y < 0 || x >= width || y >= height) return;
                var q = y * width + x;
                if (label[q] != 0 || !IsStarburstOrange(rgba[q * 4], rgba[q * 4 + 1], rgba[q * 4 + 2], rgba[q * 4 + 3])) return;
                label[q] = id;
                stack.Push(q);
            }
        }

        if (best == 0 || visible == 0 || bestSize < visible * MinStarburstShare) return 0;

        var gone = new bool[count];
        var removed = 0;
        for (var i = 0; i < count; i++)
        {
            if (label[i] != best) continue;
            gone[i] = true;
            rgba[i * 4 + 3] = 0;
            removed++;
        }

        // The starburst's soft edge: up to three pixels out from it, what is still orange-red is the starburst blended into the ground.
        for (var pass = 0; pass < 3; pass++)
        {
            var edge = new List<int>();
            for (var i = 0; i < count; i++)
            {
                if (gone[i] || rgba[i * 4 + 3] == 0 || !IsFringe(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2])) continue;
                int x = i % width, y = i / width;
                if ((x > 0 && gone[i - 1]) || (x < width - 1 && gone[i + 1]) || (y > 0 && gone[i - width]) || (y < height - 1 && gone[i + width])) edge.Add(i);
            }

            foreach (var i in edge)
            {
                gone[i] = true;
                rgba[i * 4 + 3] = 0;
                removed++;
            }
        }

        return removed;
    }

    /// <summary>The smallest box holding every visible pixel; right below left when there is none.</summary>
    internal static (int Left, int Top, int Right, int Bottom) Bounds(byte[] rgba, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (rgba[(y * width + x) * 4 + 3] < Empty) continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }

        return (left, top, right, bottom);
    }
}
