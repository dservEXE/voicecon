using System.Runtime.InteropServices;
using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using NAudio.Wave;
namespace Voicecon;
public sealed class ShareAudioPlayer : IDisposable
{
    private readonly IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(48000, 2);
    private readonly BufferedWaveProvider buffer = new(new WaveFormat(48000, 16, 2)) { BufferDuration = TimeSpan.FromMilliseconds(180), DiscardOnBufferOverflow = true };
#if VOICECON_MAC
    private readonly MacAudio output;
    public ShareAudioPlayer(int device) { output = new MacAudio(new OutputProvider(this)); output.Start(); }
#else
    private readonly WaveOutEvent output;
    public ShareAudioPlayer(int device) { output = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 60, NumberOfBuffers = 3 }; output.Init(new OutputProvider(this)); output.Play(); }
#endif
    private readonly object gate = new(); private bool disposed, haveSequence; private ushort last;
    public bool Deafened; public float Volume = 1;
    public void Add(byte[] data)
    {
        if (data.Length is < 7 or > 1281) return;
        lock (gate)
        {
            if (disposed) return; var sequence = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)); if (haveSequence && (short)(sequence - last) <= 0) return; haveSequence = true; last = sequence;
            var samples = new short[1920 * 6]; int count;
            try { count = decoder.Decode(data.AsSpan(6), samples, 5760, false) * 2; } catch (Exception) { return; }
            if (Deafened) { buffer.ClearBuffer(); return; }
            if (buffer.BufferedDuration.TotalMilliseconds > 120) buffer.ClearBuffer(); var bytes = MemoryMarshal.AsBytes(samples.AsSpan(0, count)).ToArray(); buffer.AddSamples(bytes, 0, bytes.Length);
        }
    }
    public void Dispose() { lock (gate) { disposed = true; output.Dispose(); } }
    private sealed class OutputProvider(ShareAudioPlayer owner) : IWaveProvider
    {
        public WaveFormat WaveFormat => owner.buffer.WaveFormat;
        public int Read(byte[] data, int offset, int count)
        {
            var read = owner.buffer.Read(data, offset, count); var samples = MemoryMarshal.Cast<byte, short>(data.AsSpan(offset, read));
            if (owner.Deafened) samples.Clear();
            else for (var i = 0; i < samples.Length; i++) samples[i] = AudioLevels.Limit(samples[i] * owner.Volume);
            return read;
        }
    }
}
