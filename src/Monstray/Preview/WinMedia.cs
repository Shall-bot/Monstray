using System;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Monstray.Preview;

/// <summary>
/// Video and audio conversion with Windows' own Media Foundation transcoder (Windows.Media.Transcoding):
/// built into Windows 10/11, offline, hardware-accelerated where the GPU supports it, no extra codecs shipped.
/// Reads what Windows can play (MP4, MOV, M4V, WMV, AVI, MKV, WebM with the Web Media Extensions, MP3, WAV,
/// M4A, WMA, FLAC, AAC); writes MP4 (H.264 + AAC), WMV, MP3, M4A (AAC), WAV and WMA.
/// </summary>
internal static class WinMedia
{
    public static readonly string[] VideoExts = { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm", ".3gp" };
    public static readonly string[] AudioExts = { ".mp3", ".wav", ".m4a", ".wma", ".flac", ".aac" };

    public static MediaEncodingProfile ProfileFor(string ext) => ext switch
    {
        ".mp4" => MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto),   // keeps the source resolution
        ".wmv" => MediaEncodingProfile.CreateWmv(VideoEncodingQuality.Auto),
        ".mp3" => MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High),
        ".m4a" => MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High),
        ".wav" => MediaEncodingProfile.CreateWav(AudioEncodingQuality.High),
        ".wma" => MediaEncodingProfile.CreateWma(AudioEncodingQuality.High),
        _ => throw new NotSupportedException($"Can't write {ext} files.")
    };

    /// <summary>Converts <paramref name="source"/> into <paramref name="output"/> (must not exist). Progress is 0–100.</summary>
    public static async Task TranscodeAsync(string source, string output, IProgress<double>? progress = null)
    {
        string ext = Path.GetExtension(output).ToLowerInvariant();
        var profile = ProfileFor(ext);
        StorageFile input = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(source)).AsTask().ConfigureAwait(false);
        StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(output))!).AsTask().ConfigureAwait(false);

        // Written under a temporary name and renamed at the end, so a half-made file never looks finished
        string tmpName = Path.GetFileNameWithoutExtension(output) + ".part" + ext;
        StorageFile target = await folder.CreateFileAsync(tmpName, CreationCollisionOption.GenerateUniqueName).AsTask().ConfigureAwait(false);
        string tmpPath = target.Path;
        try
        {
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            PrepareTranscodeResult prep = await transcoder.PrepareFileTranscodeAsync(input, target, profile).AsTask().ConfigureAwait(false);
            if (!prep.CanTranscode && profile.Video == null && VideoExts.Contains(Path.GetExtension(source).ToLowerInvariant()))
            {
                // Asking for sound from a video: tell the user plainly when there is no sound in it
                var clip = await Windows.Media.Editing.MediaClip.CreateFromFileAsync(input).AsTask().ConfigureAwait(false);
                if (clip.EmbeddedAudioTracks.Count == 0) throw new InvalidOperationException("this video has no sound to extract.");
            }
            if (!prep.CanTranscode)
            {
                throw new InvalidOperationException(prep.FailureReason switch
                {
                    TranscodeFailureReason.CodecNotFound => "Windows has no codec for this file (for WebM/HEVC, install the free Web Media / HEVC extensions from the Microsoft Store).",
                    TranscodeFailureReason.InvalidProfile => "this combination is not supported by Windows' encoder.",
                    _ => $"Windows could not convert this file ({prep.FailureReason})."
                });
            }
            var op = prep.TranscodeAsync();
            if (progress != null) op.Progress = (_, p) => progress.Report(p);
            await op.AsTask().ConfigureAwait(false);
            File.Move(tmpPath, output);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
