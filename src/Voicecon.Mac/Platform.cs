global using Color = System.Drawing.Color;
global using Size = System.Drawing.Size;
using NAudio.Wave;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Voicecon;

internal static class LocalSecrets
{
    [DllImport("VoiceconNative")] private static extern int profileKey([Out] byte[] key);
    private static readonly Lazy<byte[]> Key = new(() =>
    {
        var key = new byte[32];
        int result = profileKey(key);
        if (result != 0) throw new IOException($"Связка ключей macOS недоступна ({result}).");
        return key;
    });
    public static byte[] Protect(byte[] bytes)
    {
        var output = new byte[28 + bytes.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(Key.Value, 16);
        aes.Encrypt(output.AsSpan(0, 12), bytes, output.AsSpan(28), output.AsSpan(12, 16));
        return output;
    }
    public static byte[] Unprotect(byte[] bytes)
    {
        if (bytes.Length < 28) throw new CryptographicException();
        var output = new byte[bytes.Length - 28];
        using var aes = new AesGcm(Key.Value, 16);
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), output);
        return output;
    }
}

// AudioQueue supplies 20 ms blocks of signed 16-bit PCM, shared with the Windows Opus pipeline.
internal sealed class MacAudio : IDisposable
{
    private delegate void Transfer(IntPtr data, int length);
    [DllImport("VoiceconNative")] private static extern IntPtr startAudio(int input, int hz, int channels, Transfer callback);
    [DllImport("VoiceconNative")] private static extern void endAudio(IntPtr stream);
    [DllImport("VoiceconNative")] internal static extern int microphoneAllowed();
    private readonly Transfer callback;
    private readonly IWaveProvider? output;
    private IntPtr queue;
    public MacAudio(Action<byte[], int> process)
    {
        var buffer = new byte[640];
        callback = (ptr, length) =>
        {
            if (length <= 0 || length > buffer.Length) return;
            Marshal.Copy(ptr, buffer, 0, length);
            process(buffer, length);
        };
    }
    public MacAudio(IWaveProvider provider)
    {
        output = provider;
        var buffer = new byte[provider.WaveFormat.AverageBytesPerSecond / 50];
        callback = (ptr, length) =>
        {
            if (length != buffer.Length) return;
            try { provider.Read(buffer, 0, length); }
            catch (Exception) { Array.Clear(buffer); }
            Marshal.Copy(buffer, 0, ptr, length);
        };
    }
    public void Start()
    {
        var format = output?.WaveFormat;
        queue = startAudio(format == null ? 1 : 0, format?.SampleRate ?? 16000, format?.Channels ?? 1, callback);
        if (queue == IntPtr.Zero) throw new IOException("Проверьте доступ к микрофону и устройство вывода.");
    }
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref queue, IntPtr.Zero);
        if (handle != IntPtr.Zero) endAudio(handle);
        GC.KeepAlive(callback);
    }
}
