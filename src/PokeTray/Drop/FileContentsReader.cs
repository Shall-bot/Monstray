using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace PokeTray.Drop;

/// <summary>
/// Reads FileGroupDescriptorW and multi-index FileContents via raw COM IDataObject (FORMATETC.lindex = i).
/// Standard WPF DataObject.GetData("FileContents") only reads lindex = -1 / 0 (first file).
/// </summary>
public static class FileContentsReader
{
    private const int TYMED_ISTREAM = 4;
    private const int TYMED_HGLOBAL = 1;
    private const int DVASPECT_CONTENT = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalSize(IntPtr hMem);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    public sealed record VirtualFileEntry(string FileName, byte[] Bytes);

    public static List<VirtualFileEntry> ReadVirtualFiles(System.Windows.IDataObject wpfDataObject)
    {
        var results = new List<VirtualFileEntry>();
        if (wpfDataObject is not System.Runtime.InteropServices.ComTypes.IDataObject comData)
        {
            return results;
        }

        var descriptorNames = ReadDescriptorFileNames(wpfDataObject);
        if (descriptorNames.Count == 0)
        {
            return results;
        }

        short cfFileContents = unchecked((short)RegisterClipboardFormat("FileContents"));

        for (int i = 0; i < descriptorNames.Count; i++)
        {
            string rawName = descriptorNames[i];
            string cleanName = Path.GetFileName(rawName);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                cleanName = $"virtual_file_{i + 1}.bin";
            }

            byte[]? bytes = TryReadFileContentsAtIndex(comData, cfFileContents, i);
            if (bytes == null && i == 0)
            {
                // Some single-file sources expect lindex = -1
                bytes = TryReadFileContentsAtIndex(comData, cfFileContents, -1);
            }

            if (bytes != null && bytes.Length > 0)
            {
                results.Add(new VirtualFileEntry(cleanName, bytes));
            }
        }

        return results;
    }

    private static List<string> ReadDescriptorFileNames(System.Windows.IDataObject wpfDataObject)
    {
        var names = new List<string>();

        if (wpfDataObject.GetDataPresent("FileGroupDescriptorW"))
        {
            try
            {
                if (wpfDataObject.GetData("FileGroupDescriptorW") is MemoryStream ms)
                {
                    ParseFileGroupDescriptor(ms.ToArray(), isUnicode: true, names);
                    if (names.Count > 0) return names;
                }
            }
            catch { }

            if (wpfDataObject is System.Runtime.InteropServices.ComTypes.IDataObject comDataW)
            {
                short cfFgdW = unchecked((short)RegisterClipboardFormat("FileGroupDescriptorW"));
                byte[]? rawW = TryReadFileContentsAtIndex(comDataW, cfFgdW, -1);
                if (rawW != null && rawW.Length > 0)
                {
                    ParseFileGroupDescriptor(rawW, isUnicode: true, names);
                    if (names.Count > 0) return names;
                }
            }
        }

        if (wpfDataObject.GetDataPresent("FileGroupDescriptor"))
        {
            try
            {
                if (wpfDataObject.GetData("FileGroupDescriptor") is MemoryStream ms)
                {
                    ParseFileGroupDescriptor(ms.ToArray(), isUnicode: false, names);
                    if (names.Count > 0) return names;
                }
            }
            catch { }

            if (wpfDataObject is System.Runtime.InteropServices.ComTypes.IDataObject comDataA)
            {
                short cfFgdA = unchecked((short)RegisterClipboardFormat("FileGroupDescriptor"));
                byte[]? rawA = TryReadFileContentsAtIndex(comDataA, cfFgdA, -1);
                if (rawA != null && rawA.Length > 0)
                {
                    ParseFileGroupDescriptor(rawA, isUnicode: false, names);
                }
            }
        }

        return names;
    }

    private static void ParseFileGroupDescriptor(byte[] buffer, bool isUnicode, List<string> names)
    {
        if (buffer.Length < 4) return;
        uint count = BitConverter.ToUInt32(buffer, 0);
        if (count == 0 || count > 500) return;

        // FILEDESCRIPTORW size = 592 bytes, cFileName starts at offset 72 (520 bytes = 260 WCHAR)
        // FILEDESCRIPTORA size = 332 bytes, cFileName starts at offset 72 (260 bytes = 260 CHAR)
        int descriptorSize = isUnicode ? 592 : 332;
        int nameOffset = 72;
        int maxNameBytes = isUnicode ? 520 : 260;

        int offset = 4;
        for (int i = 0; i < count; i++)
        {
            if (offset + nameOffset >= buffer.Length) break;
            int available = Math.Min(maxNameBytes, buffer.Length - (offset + nameOffset));
            string raw;
            if (isUnicode)
            {
                raw = Encoding.Unicode.GetString(buffer, offset + nameOffset, available);
            }
            else
            {
                raw = Encoding.Default.GetString(buffer, offset + nameOffset, available);
            }

            int nullIdx = raw.IndexOf('\0');
            if (nullIdx >= 0) raw = raw[..nullIdx];
            if (!string.IsNullOrWhiteSpace(raw))
            {
                names.Add(raw);
            }

            offset += descriptorSize;
        }
    }

    private static byte[]? TryReadFileContentsAtIndex(
        System.Runtime.InteropServices.ComTypes.IDataObject comData,
        short cfFileContents,
        int lindex)
    {
        var formatEtc = new FORMATETC
        {
            cfFormat = cfFileContents,
            ptd = IntPtr.Zero,
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = lindex,
            tymed = TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL
        };

        try
        {
            comData.GetData(ref formatEtc, out STGMEDIUM medium);
            try
            {
                if (medium.tymed == TYMED.TYMED_ISTREAM && medium.unionmember != IntPtr.Zero)
                {
                    var iStream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                    try
                    {
                        return ReadAllBytesFromComStream(iStream);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(iStream);
                    }
                }
                else if (medium.tymed == TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
                {
                    IntPtr sizePtr = GlobalSize(medium.unionmember);
                    int size = sizePtr.ToInt32();
                    if (size <= 0) return Array.Empty<byte>();

                    IntPtr ptr = GlobalLock(medium.unionmember);
                    if (ptr == IntPtr.Zero) return null;
                    try
                    {
                        byte[] data = new byte[size];
                        Marshal.Copy(ptr, data, 0, size);
                        return data;
                    }
                    finally
                    {
                        GlobalUnlock(medium.unionmember);
                    }
                }
            }
            finally
            {
                ReleaseStgMedium(ref medium);
            }
        }
        catch
        {
            // Ignore and return null if source doesn't support this index/tymed
        }

        return null;
    }

    private static byte[] ReadAllBytesFromComStream(IStream stream)
    {
        // Seek to beginning if supported
        try
        {
            stream.Seek(0, 0, IntPtr.Zero);
        }
        catch
        {
            // Some sequential streams do not support Seek
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        IntPtr bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            while (true)
            {
                Marshal.WriteInt32(bytesReadPtr, 0);
                stream.Read(buffer, buffer.Length, bytesReadPtr);
                int read = Marshal.ReadInt32(bytesReadPtr);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytesReadPtr);
        }

        return ms.ToArray();
    }
}
