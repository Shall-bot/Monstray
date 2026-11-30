using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Monstray.Pet;

public enum PetState
{
    Walk,
    Idle,
    Catch,
    CatchCut,
    Eat,
    Sleep
}

/// <summary>
/// Decodes the official Pokémon Black/White animated Shiny Gengar GIFs (gengar_front.gif &amp; gengar_back.gif)
/// once using WPF <see cref="GifBitmapDecoder"/> with full GIF89a delta-frame disposal compositing,
/// and caches all rendered frames (including left/right horizontally flipped variants, walking stride
/// dust puffs/bobbing, and catch/eat pixel auras) as frozen <see cref="BitmapSource"/> instances
/// so zero allocations occur per animation tick.
/// </summary>
/// <summary>Gengar's colours: Shiny (grey-blue, the original Monstray look) or Classic (purple).</summary>
public enum GengarSkin { Shiny, Classic }

public static class PixelSpriteGenerator
{
    private const int CanvasWidth = 84;
    private const int CanvasHeight = 72;

    // Fixed anchor centroid (X = 39.63) matching Gengar's standing posture (#00..#41 and #77..#87).
    // Using a single constant anchor prevents any horizontal jump when transitioning between Walk and Idle!
    private const double StandingAnchorX = 39.63;

    // Frame range definitions per Sal's exact specification:
    // - Idle: #00 to #41 (42 standing/breathing frames)
    // - Walk: #42 to #78 (37 frames: 1 complete jump-walk cycle ending seamlessly into Idle #00)
    public const int IdleStartFrame = 0;
    public const int IdleFrameCount = 42; // #00..#41
    public const int WalkStartFrame = 42;
    public const int WalkEndFrame = 78;   // #42..#78 inclusive (1 full cycle)
    public const int WalkFrameCount = WalkEndFrame - WalkStartFrame + 1; // 37 frames

    private sealed class DecodedGifFrame
    {
        public readonly int Width;
        public readonly int Height;
        public readonly uint[] Pixels;

        public DecodedGifFrame(int width, int height, uint[] pixels)
        {
            Width = width;
            Height = height;
            Pixels = pixels;
        }
    }

    private static DecodedGifFrame[] FrontFrames;
    private static DecodedGifFrame[] BackFrames;

    /// <summary>Colour set in use. Both sets have the same 88-frame layout, so states and timings are shared.</summary>
    public static GengarSkin Skin { get; private set; } = GengarSkin.Shiny;

    private static string AssetPrefix(GengarSkin skin) => skin == GengarSkin.Classic ? "gengar_classic_" : "gengar_";

    /// <summary>
    /// Switches Gengar's colours. Decodes the other GIF pair (a few ms) and empties the frame cache;
    /// frames are rebuilt on first use, so the next animation tick already shows the new colours.
    /// </summary>
    public static void SetSkin(GengarSkin skin)
    {
        if (skin == Skin) return;
        var front = DecodeGifFrames(AssetPrefix(skin) + "front.gif");
        var back = DecodeGifFrames(AssetPrefix(skin) + "back.gif");
        if (front.Length != FrontFrames.Length || back.Length != BackFrames.Length)
        {
            throw new InvalidDataException($"The {skin} Gengar GIFs must have the same frame count as the Shiny ones.");
        }
        FrontFrames = front;
        BackFrames = back;
        Skin = skin;
        foreach (var bucket in StateFrameCache) Array.Clear(bucket);
    }

    // Pre-allocated O(1) lookup tables indexed by [(int)state * 2 + (facingLeft ? 1 : 0)][frameIndex]
    // Guarantees zero heap allocations per tick.
    private static readonly BitmapSource?[][] StateFrameCache;

    public static int FrontFrameCount => FrontFrames.Length;
    public static int BackFrameCount => BackFrames.Length;

    static PixelSpriteGenerator()
    {
        FrontFrames = DecodeGifFrames(AssetPrefix(GengarSkin.Shiny) + "front.gif");
        BackFrames = DecodeGifFrames(AssetPrefix(GengarSkin.Shiny) + "back.gif");

        int stateBuckets = Enum.GetValues<PetState>().Length * 2;
        StateFrameCache = new BitmapSource?[stateBuckets][];

        for (int s = 0; s < Enum.GetValues<PetState>().Length; s++)
        {
            var state = (PetState)s;
            int count = GetFrameCountForState(state);
            StateFrameCache[s * 2] = new BitmapSource?[count];
            StateFrameCache[s * 2 + 1] = new BitmapSource?[count];
        }

        // Pre-warm Idle and Walk frames (both left and right facing) at startup so walking/idling never allocates.
        for (int i = 0; i < IdleFrameCount; i++)
        {
            _ = CreateSprite(PetState.Idle, i, facingLeft: false);
            _ = CreateSprite(PetState.Idle, i, facingLeft: true);
        }
        for (int i = 0; i < WalkFrameCount; i++)
        {
            _ = CreateSprite(PetState.Walk, i, facingLeft: false);
            _ = CreateSprite(PetState.Walk, i, facingLeft: true);
        }
    }

    public static int GetFrameCountForState(PetState state)
    {
        return state switch
        {
            PetState.Walk => WalkFrameCount, // 37 frames (#42..#78)
            PetState.Idle => IdleFrameCount, // 42 frames (#00..#41)
            PetState.Catch or PetState.CatchCut => BackFrames.Length,
            PetState.Eat => BackFrames.Length,
            PetState.Sleep => 4,
            _ => IdleFrameCount
        };
    }

    public static BitmapSource CreateSprite(PetState state, int frameIndex, bool facingLeft)
    {
        int bucketIndex = ((int)state * 2) + (facingLeft ? 1 : 0);
        BitmapSource?[] bucket = StateFrameCache[bucketIndex];
        int count = bucket.Length;
        int normalizedFrame = ((frameIndex % count) + count) % count;

        BitmapSource? cached = bucket[normalizedFrame];
        if (cached is not null)
        {
            return cached;
        }

        BitmapSource created = BuildStateFrame(state, normalizedFrame, facingLeft);
        bucket[normalizedFrame] = created;
        return created;
    }

    private static BitmapSource BuildStateFrame(PetState state, int frameIndex, bool facingLeft)
    {
        uint[] canvas = new uint[CanvasWidth * CanvasHeight];

        // Choose source GIF frame:
        // - Idle uses Shiny Gengar Front #00..#41
        // - Walk uses Shiny Gengar Front #42..#78 (jump sequence ending when left foot lands at #77-#78)
        // - Catch / CatchCut use Shiny Gengar Back (#42..#78 jump or full back animation)
        // - Eat alternates Back -> Front with celebratory pixel sparkles as Gengar gobbles the item
        bool useBackSprite = state is PetState.Catch or PetState.CatchCut
            || (state == PetState.Eat && (frameIndex % 24) < 10);

        DecodedGifFrame[] sourceBank = useBackSprite ? BackFrames : FrontFrames;
        int sourceGifIndex = state switch
        {
            PetState.Walk => WalkStartFrame + (frameIndex % WalkFrameCount),
            PetState.Idle => IdleStartFrame + (frameIndex % IdleFrameCount),
            _ => frameIndex % sourceBank.Length
        };
        DecodedGifFrame src = sourceBank[sourceGifIndex % sourceBank.Length];

        // Use a single fixed horizontal anchor (StandingAnchorX = 39.63) for both Walk and Idle
        // so transitioning from Walk (#78) -> Idle (#00) -> Walk (#42) has 0px horizontal shift/glitch!
        int normalOffsetX = (int)Math.Round((CanvasWidth / 2.0) - StandingAnchorX);
        int flippedOffsetX = (int)Math.Round((CanvasWidth / 2.0) - (src.Width - 1.0 - StandingAnchorX));

        int strideOffsetY = 0;
        if (state == PetState.Eat)
        {
            strideOffsetY = (frameIndex % 4 < 2) ? -2 : 0;
        }

        // Flush-to-bottom alignment:
        // In gengar_front.gif, standing feet are at Y=61 (left foot) and Y=64 (right foot, bottom row).
        // Shifting baseY to (CanvasHeight - src.Height + 2) places both feet right on the bottom edge of the canvas
        // so Gengar stands directly on top of the Windows taskbar with zero floating gap!
        int baseX = facingLeft ? flippedOffsetX : normalOffsetX;
        int baseY = (CanvasHeight - src.Height + 2) + strideOffsetY;

        BlitSprite(canvas, src, baseX, baseY, flipHorizontally: !facingLeft, dimForSleep: state == PetState.Sleep);

        // 4. State-specific pixel-art overlays (Catch aura, Cut aura, Eat sparkles, Sleep Zzz)
        if (state == PetState.Catch)
        {
            ApplyPixelOutlineAura(canvas, 0xFF38BDF8u, frameIndex); // Cyan Catch Aura
            DrawCornerBrackets(canvas, 0xFF38BDF8u);
        }
        else if (state == PetState.CatchCut)
        {
            ApplyPixelOutlineAura(canvas, 0xFFEF4444u, frameIndex); // Crimson Cut Aura
            DrawCornerBrackets(canvas, 0xFFEF4444u);
        }
        else if (state == PetState.Eat)
        {
            DrawEatSparkles(canvas, frameIndex);
        }
        else if (state == PetState.Sleep)
        {
            DrawSleepZzz(canvas, frameIndex);
        }

        // Premultiplied, the format WPF draws with: a Bgra32 frame makes WPF keep a converted copy of every frame it has
        // shown (measured: ~8.5 MB more working set for the walk/idle animation). Same pixels on screen.
        Premultiply(canvas);
        var bmp = BitmapSource.Create(
            CanvasWidth,
            CanvasHeight,
            96,
            96,
            PixelFormats.Pbgra32,
            null,
            canvas,
            CanvasWidth * 4);

        bmp.Freeze();
        return bmp;
    }

    /// <summary>Straight BGRA → premultiplied BGRA, in place (opaque and fully transparent pixels are unchanged).</summary>
    private static void Premultiply(uint[] px)
    {
        for (int i = 0; i < px.Length; i++)
        {
            uint p = px[i];
            uint a = p >> 24;
            if (a == 255) continue;
            if (a == 0) { px[i] = 0; continue; }
            uint r = ((p >> 16) & 0xFF) * a / 255, g = ((p >> 8) & 0xFF) * a / 255, b = (p & 0xFF) * a / 255;
            px[i] = (a << 24) | (r << 16) | (g << 8) | b;
        }
    }

    private static void DrawGroundShadow(uint[] canvas, PetState state, int walkCycle)
    {
        int centerX = CanvasWidth / 2;
        int centerY = CanvasHeight - 3;
        int radiusX = state == PetState.Walk && (walkCycle is 1 or 2 or 5 or 6) ? 20 : 23;
        int radiusY = 3;

        const uint shadowCore = 0x781E1B2Eu; // Semi-transparent dark indigo shadow
        const uint shadowEdge = 0x401E1B2Eu;

        for (int dy = -radiusY; dy <= radiusY; dy++)
        {
            int py = centerY + dy;
            if (py < 0 || py >= CanvasHeight) continue;

            for (int dx = -radiusX; dx <= radiusX; dx++)
            {
                int px = centerX + dx;
                if (px < 0 || px >= CanvasWidth) continue;

                double norm = ((double)(dx * dx) / (radiusX * radiusX)) + ((double)(dy * dy) / (radiusY * radiusY));
                if (norm <= 0.65)
                {
                    canvas[py * CanvasWidth + px] = shadowCore;
                }
                else if (norm <= 1.0)
                {
                    canvas[py * CanvasWidth + px] = shadowEdge;
                }
            }
        }
    }

    private static void DrawWalkingDustPuffs(uint[] canvas, int frameIndex, bool facingLeft)
    {
        // Ghostly lavender & pale mist pixel puffs trailing behind Gengar's feet during each stride
        const uint puffBright = 0xFFD8B4FEu; // Light purple mist
        const uint puffMid = 0xCCA855F7u;    // Shiny Gengar shadow-purple
        const uint puffSoft = 0x886366F1u;   // Indigo wisp

        int phase = frameIndex % 8;
        int trailDir = facingLeft ? 1 : -1; // Trail behind movement direction
        int footBaseX = (CanvasWidth / 2) + (trailDir * 18);
        int footBaseY = CanvasHeight - 6;

        // Primary puff rises and drifts backward over phases 0..3 and 4..7
        int subPhase = phase % 4;
        int puffX = footBaseX + (trailDir * (subPhase * 2));
        int puffY = footBaseY - subPhase;

        if (subPhase == 0 || subPhase == 1)
        {
            SetPixelSafe(canvas, puffX, puffY, puffBright);
            SetPixelSafe(canvas, puffX + trailDir, puffY, puffMid);
            SetPixelSafe(canvas, puffX, puffY - 1, puffMid);
            SetPixelSafe(canvas, puffX + trailDir, puffY - 1, puffSoft);
        }
        else if (subPhase == 2)
        {
            SetPixelSafe(canvas, puffX, puffY - 1, puffMid);
            SetPixelSafe(canvas, puffX + trailDir, puffY - 2, puffSoft);
            SetPixelSafe(canvas, puffX - trailDir, puffY, puffSoft);
        }
        else
        {
            SetPixelSafe(canvas, puffX + trailDir, puffY - 2, puffSoft);
        }

        // Secondary opposite-foot step spark on alternating stride
        int altFootX = (CanvasWidth / 2) - (trailDir * 8);
        if (phase is 1 or 5)
        {
            SetPixelSafe(canvas, altFootX, footBaseY - 1, puffMid);
            SetPixelSafe(canvas, altFootX + trailDir, footBaseY - 2, puffSoft);
        }
    }

    private static void BlitSprite(
        uint[] canvas,
        DecodedGifFrame src,
        int offsetX,
        int offsetY,
        bool flipHorizontally,
        bool dimForSleep)
    {
        for (int sy = 0; sy < src.Height; sy++)
        {
            int dy = offsetY + sy;
            if (dy < 0 || dy >= CanvasHeight) continue;

            int srcRowOffset = sy * src.Width;
            int dstRowOffset = dy * CanvasWidth;

            for (int sx = 0; sx < src.Width; sx++)
            {
                int actualSx = flipHorizontally ? (src.Width - 1 - sx) : sx;
                uint pixel = src.Pixels[srcRowOffset + actualSx];
                uint alpha = pixel >> 24;
                if (alpha == 0) continue;

                int dx = offsetX + sx;
                if (dx < 0 || dx >= CanvasWidth) continue;

                if (dimForSleep)
                {
                    uint r = ((pixel >> 16) & 0xFF) * 3 / 4;
                    uint g = ((pixel >> 8) & 0xFF) * 3 / 4;
                    uint b = (pixel & 0xFF) * 7 / 8;
                    pixel = (alpha << 24) | (r << 16) | (g << 8) | b;
                }

                canvas[dstRowOffset + dx] = pixel;
            }
        }
    }

    private static void ApplyPixelOutlineAura(uint[] canvas, uint auraColor, int frameIndex)
    {
        // Pulsing 1px outer pixel aura around Gengar when catching/cutting files
        uint[] snapshot = (uint[])canvas.Clone();
        bool pulseBright = (frameIndex % 6) < 3;
        uint SecondaryAura = pulseBright ? 0xFFFFFFFFu : auraColor;

        for (int y = 1; y < CanvasHeight - 5; y++)
        {
            int row = y * CanvasWidth;
            for (int x = 1; x < CanvasWidth - 1; x++)
            {
                if ((snapshot[row + x] >> 24) != 0) continue;

                bool touchesOpaque =
                    (snapshot[row + x - 1] >> 24) > 200 ||
                    (snapshot[row + x + 1] >> 24) > 200 ||
                    (snapshot[(y - 1) * CanvasWidth + x] >> 24) > 200 ||
                    (snapshot[(y + 1) * CanvasWidth + x] >> 24) > 200;

                if (touchesOpaque)
                {
                    canvas[row + x] = ((x + y + frameIndex) % 7 == 0) ? SecondaryAura : auraColor;
                }
            }
        }
    }

    private static void DrawCornerBrackets(uint[] canvas, uint color)
    {
        const int margin = 2;
        const int len = 6;

        for (int i = 0; i < len; i++)
        {
            // Top-left
            SetPixelSafe(canvas, margin + i, margin, color);
            SetPixelSafe(canvas, margin, margin + i, color);

            // Top-right
            SetPixelSafe(canvas, CanvasWidth - 1 - margin - i, margin, color);
            SetPixelSafe(canvas, CanvasWidth - 1 - margin, margin + i, color);

            // Bottom-left
            SetPixelSafe(canvas, margin + i, CanvasHeight - 1 - margin, color);
            SetPixelSafe(canvas, margin, CanvasHeight - 1 - margin - i, color);

            // Bottom-right
            SetPixelSafe(canvas, CanvasWidth - 1 - margin - i, CanvasHeight - 1 - margin, color);
            SetPixelSafe(canvas, CanvasWidth - 1 - margin, CanvasHeight - 1 - margin - i, color);
        }
    }

    private static void DrawEatSparkles(uint[] canvas, int frameIndex)
    {
        const uint gold = 0xFFFACC15u;
        const uint mint = 0xFF4ADE80u;
        const uint white = 0xFFFFFFFFu;

        int phase = frameIndex % 6;
        int yLift = phase;

        DrawPlusSparkle(canvas, 14, 18 - yLift, (phase % 2 == 0) ? gold : white);
        DrawPlusSparkle(canvas, CanvasWidth - 15, 16 - yLift, (phase % 2 == 0) ? mint : gold);
        DrawPlusSparkle(canvas, CanvasWidth / 2, 8 - (yLift / 2), white);
    }

    private static void DrawPlusSparkle(uint[] canvas, int cx, int cy, uint color)
    {
        SetPixelSafe(canvas, cx, cy, 0xFFFFFFFFu);
        SetPixelSafe(canvas, cx - 1, cy, color);
        SetPixelSafe(canvas, cx + 1, cy, color);
        SetPixelSafe(canvas, cx, cy - 1, color);
        SetPixelSafe(canvas, cx, cy + 1, color);
    }

    private static void DrawSleepZzz(uint[] canvas, int frameIndex)
    {
        const uint zColor = 0xFFE2E8F0u;
        int bob = (frameIndex % 2 == 0) ? 0 : -1;
        int bx = CanvasWidth - 18;
        int by = 8 + bob;

        // Crisp 4x4 pixel 'Z'
        for (int i = 0; i < 4; i++)
        {
            SetPixelSafe(canvas, bx + i, by, zColor);
            SetPixelSafe(canvas, bx + (3 - i), by + i, zColor);
            SetPixelSafe(canvas, bx + i, by + 3, zColor);
        }
    }

    private static double GetHorizontalOpaqueCentroid(DecodedGifFrame src)
    {
        long sumX = 0;
        long count = 0;
        for (int y = 0; y < src.Height; y++)
        {
            int row = y * src.Width;
            for (int x = 0; x < src.Width; x++)
            {
                if ((src.Pixels[row + x] >> 24) > 128)
                {
                    sumX += x;
                    count++;
                }
            }
        }
        return count > 0 ? ((double)sumX / count) : (src.Width / 2.0);
    }

    private static void SetPixelSafe(uint[] canvas, int x, int y, uint color)
    {
        if ((uint)x < CanvasWidth && (uint)y < CanvasHeight)
        {
            canvas[y * CanvasWidth + x] = color;
        }
    }

    private static DecodedGifFrame[] DecodeGifFrames(string assetFileName)
    {
        using Stream stream = OpenGifStream(assetFileName);
        var decoder = new GifBitmapDecoder(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0)
        {
            throw new InvalidOperationException($"GIF '{assetFileName}' contains 0 frames.");
        }

        int logicalWidth = GetMetadataUShort(decoder.Metadata, "/logscrdesc/Width", decoder.Frames[0].PixelWidth);
        int logicalHeight = GetMetadataUShort(decoder.Metadata, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);

        uint[] accumulator = new uint[logicalWidth * logicalHeight];
        uint[] previousAccumulator = new uint[logicalWidth * logicalHeight];
        var result = new DecodedGifFrame[decoder.Frames.Count];

        for (int i = 0; i < decoder.Frames.Count; i++)
        {
            BitmapFrame rawFrame = decoder.Frames[i];
            var meta = rawFrame.Metadata as BitmapMetadata;

            int frameLeft = GetMetadataUShort(meta, "/imgdesc/Left", 0);
            int frameTop = GetMetadataUShort(meta, "/imgdesc/Top", 0);
            int frameWidth = rawFrame.PixelWidth;
            int frameHeight = rawFrame.PixelHeight;
            byte disposal = GetMetadataByte(meta, "/grctlext/Disposal", 0);

            // Preserve state prior to drawing this sub-frame (used if disposal == 3)
            Array.Copy(accumulator, previousAccumulator, accumulator.Length);

            var bgraFrame = new FormatConvertedBitmap(rawFrame, PixelFormats.Bgra32, null, 0);
            uint[] patch = new uint[frameWidth * frameHeight];
            bgraFrame.CopyPixels(patch, frameWidth * 4, 0);

            for (int py = 0; py < frameHeight; py++)
            {
                int dstY = frameTop + py;
                if ((uint)dstY >= (uint)logicalHeight) continue;

                int srcRow = py * frameWidth;
                int dstRow = dstY * logicalWidth;

                for (int px = 0; px < frameWidth; px++)
                {
                    int dstX = frameLeft + px;
                    if ((uint)dstX >= (uint)logicalWidth) continue;

                    uint c = patch[srcRow + px];
                    if ((c >> 24) != 0)
                    {
                        accumulator[dstRow + dstX] = c;
                    }
                }
            }

            // Snapshot full composited frame
            uint[] frameCopy = new uint[accumulator.Length];
            Array.Copy(accumulator, frameCopy, accumulator.Length);
            result[i] = new DecodedGifFrame(logicalWidth, logicalHeight, frameCopy);

            // Apply GIF89a disposal method for next frame
            if (disposal == 2)
            {
                // Restore sub-frame area to transparent background
                for (int py = 0; py < frameHeight; py++)
                {
                    int dstY = frameTop + py;
                    if ((uint)dstY >= (uint)logicalHeight) continue;
                    int dstRow = dstY * logicalWidth;

                    for (int px = 0; px < frameWidth; px++)
                    {
                        int dstX = frameLeft + px;
                        if ((uint)dstX >= (uint)logicalWidth) continue;
                        accumulator[dstRow + dstX] = 0x00000000u;
                    }
                }
            }
            else if (disposal == 3)
            {
                // Restore to previous canvas before this sub-frame was drawn
                Array.Copy(previousAccumulator, accumulator, accumulator.Length);
            }
        }

        return result;
    }

    private static Stream OpenGifStream(string assetFileName)
    {
        // 1. Prefer EmbeddedResource stream so single-file/any working directory always works
        var asm = Assembly.GetExecutingAssembly();
        string expectedSuffix = $".Assets.{assetFileName}";
        foreach (string resName in asm.GetManifestResourceNames())
        {
            if (resName.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase) ||
                resName.EndsWith(assetFileName, StringComparison.OrdinalIgnoreCase))
            {
                Stream? embedded = asm.GetManifestResourceStream(resName);
                if (embedded is not null)
                {
                    return embedded;
                }
            }
        }

        // 2. Fallback to file in Assets output directory
        string filePath = Path.Combine(AppContext.BaseDirectory, "Assets", assetFileName);
        if (File.Exists(filePath))
        {
            return File.OpenRead(filePath);
        }

        throw new FileNotFoundException($"Could not locate Gengar GIF asset '{assetFileName}'.");
    }

    private static int GetMetadataUShort(ImageMetadata? metadata, string query, int fallback)
    {
        if (metadata is BitmapMetadata bmpMeta && bmpMeta.ContainsQuery(query))
        {
            object? val = bmpMeta.GetQuery(query);
            if (val is ushort u) return u;
            if (val is int i) return i;
        }
        return fallback;
    }

    private static byte GetMetadataByte(BitmapMetadata? bmpMeta, string query, byte fallback)
    {
        if (bmpMeta is not null && bmpMeta.ContainsQuery(query))
        {
            object? val = bmpMeta.GetQuery(query);
            if (val is byte b) return b;
        }
        return fallback;
    }
}
