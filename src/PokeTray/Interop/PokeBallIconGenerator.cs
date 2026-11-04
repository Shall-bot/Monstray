using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PokeTray.Interop;

/// <summary>
/// Generates a crisp 16x16 and 32x32 pixel-art PokéBall icon (HICON and .ico file)
/// so the executable, window, and system tray all display a pixel PokéBall without external asset dependencies.
/// </summary>
public static class PokeBallIconGenerator
{
    private const int Size = 16;

    // 16x16 Pixel-art PokéBall palette:
    // '.' = Transparent
    // 'K' = Black border/band (#111111)
    // 'R' = PokéBall Red top (#EF4444)
    // 'D' = Dark Red shading (#B91C1C)
    // 'H' = White highlight on red (#FCA5A5)
    // 'W' = Pure White bottom/center (#FFFFFF)
    // 'G' = Light gray bottom shading (#CBD5E1)
    private static readonly string[] Pattern16 =
    {
        ".....KKKKKK.....",
        "...KKRRRRRRKK...",
        "..KRRHHRRRRRRK..",
        ".KRRHHHHRRRRRDK.",
        ".KRRRRRRRRRRDDK.",
        "KRRRRRRRRRRRRDDK",
        "KRRRRRKKKKRRRRDK",
        "KKKKKKWWWWKKKKKK",
        "KKKKKKWWWWKKKKKK",
        "KWWWWWKKKKWWWWGK",
        "KWWWWWWWWWWWWGGK",
        ".KWWWWWWWWWWGGK.",
        ".KWWWWWWWWGGGGK.",
        "..KWWWWGGGGGGK..",
        "...KKGGGGGGKK...",
        ".....KKKKKK....."
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO icon);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, IntPtr lpvBits);

    public static uint[] GetPixels32(int scale = 2)
    {
        int dim = Size * scale;
        uint[] pixels = new uint[dim * dim];

        for (int y = 0; y < dim; y++)
        {
            string row = Pattern16[y / scale];
            for (int x = 0; x < dim; x++)
            {
                char c = row[x / scale];
                pixels[y * dim + x] = MapColor(c);
            }
        }
        return pixels;
    }

    public static System.Windows.Media.Imaging.BitmapSource CreateBitmapSource(int scale = 2)
    {
        int dim = Size * scale;
        uint[] pixels = GetPixels32(scale);
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            dim,
            dim,
            96,
            96,
            System.Windows.Media.PixelFormats.Bgra32,
            null,
            pixels,
            dim * 4);
        bmp.Freeze();
        return bmp;
    }

    public static IntPtr CreateHIcon(int scale = 2)
    {
        int dim = Size * scale;
        uint[] pixels = GetPixels32(scale);

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = dim,
            biHeight = -dim, // Top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hbmColor = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr ppvBits, IntPtr.Zero, 0);
        if (hbmColor == IntPtr.Zero) return NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION);

        IntPtr hbmMask = CreateBitmap(dim, dim, 1, 1, IntPtr.Zero);
        try
        {
            int[] signedPixels = new int[pixels.Length];
            Buffer.BlockCopy(pixels, 0, signedPixels, 0, pixels.Length * sizeof(uint));
            Marshal.Copy(signedPixels, 0, ppvBits, signedPixels.Length);

            var ii = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };

            IntPtr hIcon = CreateIconIndirect(ref ii);
            return hIcon != IntPtr.Zero ? hIcon : NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION);
        }
        finally
        {
            if (hbmColor != IntPtr.Zero) NativeMethods.DeleteObject(hbmColor);
            if (hbmMask != IntPtr.Zero) NativeMethods.DeleteObject(hbmMask);
        }
    }

    /// <summary>
    /// Writes a standard 32x32 32-bit ARGB .ico file to disk for ApplicationIcon compilation or shortcut icon.
    /// </summary>
    public static void WriteIcoFile(string filePath)
    {
        const int dim = 32;
        uint[] pixelsTopDown = GetPixels32(scale: 2);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // ICONDIR (6 bytes)
        bw.Write((ushort)0); // Reserved
        bw.Write((ushort)1); // Type = 1 (Icon)
        bw.Write((ushort)1); // Count = 1 image

        int xorBytes = dim * dim * 4;
        int andRowBytes = ((dim + 31) / 32) * 4;
        int andBytes = andRowBytes * dim;
        int bmpInfoSize = 40 + xorBytes + andBytes;

        // ICONDIRENTRY (16 bytes)
        bw.Write((byte)dim);        // Width
        bw.Write((byte)dim);        // Height
        bw.Write((byte)0);          // ColorCount
        bw.Write((byte)0);          // Reserved
        bw.Write((ushort)1);        // Planes
        bw.Write((ushort)32);       // BitCount
        bw.Write((uint)bmpInfoSize);// BytesInRes
        bw.Write((uint)22);         // ImageOffset (6 + 16)

        // BITMAPINFOHEADER (40 bytes) - bottom-up height = dim * 2
        bw.Write((uint)40);         // biSize
        bw.Write((int)dim);         // biWidth
        bw.Write((int)(dim * 2));   // biHeight (XOR + AND)
        bw.Write((ushort)1);        // biPlanes
        bw.Write((ushort)32);       // biBitCount
        bw.Write((uint)0);          // biCompression
        bw.Write((uint)(xorBytes + andBytes));
        bw.Write((int)0);
        bw.Write((int)0);
        bw.Write((uint)0);
        bw.Write((uint)0);

        // Write bottom-up BGRA pixels
        for (int y = dim - 1; y >= 0; y--)
        {
            for (int x = 0; x < dim; x++)
            {
                bw.Write(pixelsTopDown[y * dim + x]);
            }
        }

        // Write AND mask (all 0 since 32-bit alpha channel is used, or 1 where transparent)
        byte[] andMask = new byte[andBytes];
        for (int y = dim - 1; y >= 0; y--)
        {
            int rowIndex = (dim - 1 - y) * andRowBytes;
            for (int x = 0; x < dim; x++)
            {
                uint argb = pixelsTopDown[y * dim + x];
                if ((argb >> 24) == 0)
                {
                    andMask[rowIndex + (x / 8)] |= (byte)(0x80 >> (x % 8));
                }
            }
        }
        bw.Write(andMask);

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllBytes(filePath, ms.ToArray());
    }

    private static uint MapColor(char c)
    {
        return c switch
        {
            'K' => 0xFF111111u,
            'R' => 0xFFEF4444u,
            'D' => 0xFFB91C1Cu,
            'H' => 0xFFFCA5A5u,
            'W' => 0xFFFFFFFFu,
            'G' => 0xFFCBD5E1u,
            _ => 0x00000000u
        };
    }
}
