using System;
using System.Diagnostics;
#if NETFRAMEWORK
using System.Drawing;
using System.Drawing.Imaging;
#endif
using System.IO;
using System.Runtime.InteropServices;

// The frames the game draws, piped into ffmpeg as raw RGBA at 60 a second (FFMPEG, or ffmpeg on PATH)
sealed class Capture
{
    readonly Process _ffmpeg;
    readonly Stream _in;

    public Capture(string path, int w, int h)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string exe = Environment.GetEnvironmentVariable("FFMPEG") ?? "ffmpeg";
        _ffmpeg = Process.Start(new ProcessStartInfo(exe,
            // (the input's queue kept short, so a slower encoder holds the game back instead of filling memory: a
            // 6-minute run ran ffmpeg out of memory; the GPU's encoder, PCAPTURE_CODEC to change it)
            $"-y -nostdin -loglevel warning -thread_queue_size 16 -f rawvideo -pix_fmt rgba -s {w}x{h} -r 60 -i pipe:0 " +
            (Environment.GetEnvironmentVariable("PCAPTURE_CODEC") ?? "-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 16 -b:v 0") +
            $" -pix_fmt yuv420p \"{path}\"")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        });
        // (ffmpeg's messages kept beside the video)
        var log = new StreamWriter(path + ".ffmpeg.log") { AutoFlush = true };
        _ffmpeg.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
        _ffmpeg.BeginErrorReadLine();
        _in = _ffmpeg.StandardInput.BaseStream;
    }

    public void Write(byte[] rgba) => _in.Write(rgba, 0, rgba.Length);

    public void Finish()
    {
        _in.Close();
        _ffmpeg.WaitForExit();
    }

    public static void SavePng(byte[] rgba, int w, int h, string path)
    {
#if !NETFRAMEWORK
        throw new PlatformNotSupportedException("--shots: the .NET Framework build only");
#else
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = 255;
        }
        Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        bmp.UnlockBits(data);
        bmp.Save(path, ImageFormat.Png);
#endif
    }
}
