using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SpectraRealtekStudio.Core.Interop;

namespace SpectraRealtekStudio.Core.Services;

public enum SpeakerTestChannel
{
    FrontLeft = 0,
    FrontRight = 1,
    Center = 2,
    Subwoofer = 3,
    RearLeft = 4,
    RearRight = 5,
    SideLeft = 6,
    SideRight = 7,
    AllStereoSweep = 8
}

/// <summary>
/// Synthesizes clean harmonic test chimes in-memory and plays them through the active Windows audio engine
/// to verify individual speaker channels, EQ response, and EAX environment reverb.
/// </summary>
public sealed class SpeakerTestToneService
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_MEMORY = 0x0004;
    private const uint SND_NODEFAULT = 0x0002;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private const uint SpeakerFrontLeft = 0x1u;
    private const uint SpeakerFrontRight = 0x2u;
    private const uint SpeakerFrontCenter = 0x4u;
    private const uint SpeakerLowFrequency = 0x8u;
    private const uint SpeakerBackLeft = 0x10u;
    private const uint SpeakerBackRight = 0x20u;
    private const uint SpeakerSideLeft = 0x200u;
    private const uint SpeakerSideRight = 0x400u;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(byte[]? pszSound, IntPtr hmod, uint fdwSound);

    private readonly object _channelToneLock = new();
    private CancellationTokenSource? _channelToneCts;
    private byte[]? _activeWavBuffer;
    private string _lastChannelTestStatus = string.Empty;

    /// <summary>
    /// Describes how the most recent <see cref="PlayChannelTestToneAsync"/> call was routed
    /// (which multichannel output slot was used), for display in the UI.
    /// </summary>
    public string LastChannelTestStatus => _lastChannelTestStatus;

    public void Stop()
    {
        CancelActiveChannelTone();
        try
        {
            PlaySound(null, IntPtr.Zero, 0);
        }
        catch
        {
        }
        _activeWavBuffer = null;
    }

    private void CancelActiveChannelTone()
    {
        CancellationTokenSource? cts;
        lock (_channelToneLock)
        {
            cts = _channelToneCts;
            _channelToneCts = null;
        }
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    public static uint DefaultChannelMaskForChannelCount(int channels) => channels switch
    {
        1 => SpeakerFrontCenter,
        2 => SpeakerFrontLeft | SpeakerFrontRight,
        4 => SpeakerFrontLeft | SpeakerFrontRight | SpeakerBackLeft | SpeakerBackRight,
        6 => 0x3Fu,
        8 => 0x63Fu,
        _ => 0u
    };

    public static int CountChannelsInMask(uint channelMask)
    {
        int count = 0;
        uint m = channelMask;
        while (m != 0)
        {
            count += (int)(m & 1u);
            m >>= 1;
        }
        return count;
    }

    public static int IndexOfChannelBit(uint channelMask, uint channelBit)
    {
        if (channelBit == 0)
            return -1;
        int index = 0;
        for (int bit = 0; bit < 32; bit++)
        {
            uint candidate = 1u << bit;
            if ((channelMask & candidate) == 0)
                continue;
            if (candidate == channelBit)
                return index;
            index++;
        }
        return -1;
    }

    private static uint ChannelBitForSpeaker(SpeakerTestChannel channel) => channel switch
    {
        SpeakerTestChannel.FrontLeft => SpeakerFrontLeft,
        SpeakerTestChannel.FrontRight => SpeakerFrontRight,
        SpeakerTestChannel.Center => SpeakerFrontCenter,
        SpeakerTestChannel.Subwoofer => SpeakerLowFrequency,
        SpeakerTestChannel.RearLeft => SpeakerBackLeft,
        SpeakerTestChannel.RearRight => SpeakerBackRight,
        SpeakerTestChannel.SideLeft => SpeakerSideLeft,
        SpeakerTestChannel.SideRight => SpeakerSideRight,
        _ => 0u
    };

    /// <summary>
    /// Maps a requested speaker to the zero-based interleaved channel slot(s) of a WAVEFORMATEXTENSIBLE
    /// stream with the given channel mask (slots follow ascending channel-bit order, as WASAPI requires).
    /// Side is mapped onto Rear (and vice versa) when the layout only exposes one surround pair, and
    /// Center/Subwoofer fall back to both front channels on stereo layouts.
    /// </summary>
    public static int[] ResolveOutputChannelIndices(uint channelMask, SpeakerTestChannel channel)
    {
        if (channelMask == 0)
            return Array.Empty<int>();

        if (channel == SpeakerTestChannel.AllStereoSweep)
        {
            int count = CountChannelsInMask(channelMask);
            var all = new int[count];
            for (int i = 0; i < count; i++)
                all[i] = i;
            return all;
        }

        uint bit = ChannelBitForSpeaker(channel);
        if (bit == 0)
            return Array.Empty<int>();

        int index = IndexOfChannelBit(channelMask, bit);
        if (index >= 0)
            return new[] { index };

        // Layout has only one surround pair (5.1 Rear or 5.1 Side): use it for both Rear and Side buttons.
        if (channel is SpeakerTestChannel.SideLeft or SpeakerTestChannel.SideRight)
        {
            index = IndexOfChannelBit(channelMask, channel == SpeakerTestChannel.SideLeft ? SpeakerBackLeft : SpeakerBackRight);
            if (index >= 0)
                return new[] { index };
        }
        else if (channel is SpeakerTestChannel.RearLeft or SpeakerTestChannel.RearRight)
        {
            index = IndexOfChannelBit(channelMask, channel == SpeakerTestChannel.RearLeft ? SpeakerSideLeft : SpeakerSideRight);
            if (index >= 0)
                return new[] { index };
        }
        else if (channel is SpeakerTestChannel.Center or SpeakerTestChannel.Subwoofer)
        {
            // Stereo layout: no dedicated center/LFE channel; play on both front channels.
            int fl = IndexOfChannelBit(channelMask, SpeakerFrontLeft);
            int fr = IndexOfChannelBit(channelMask, SpeakerFrontRight);
            if (fl >= 0 && fr >= 0)
                return new[] { fl, fr };
            if (fl >= 0)
                return new[] { fl };
            if (fr >= 0)
                return new[] { fr };
        }

        return Array.Empty<int>();
    }

    public static double GetChannelToneFrequencyHz(SpeakerTestChannel channel) => channel switch
    {
        SpeakerTestChannel.Subwoofer => 68.0, // Deep LFE bass pulse
        SpeakerTestChannel.Center => 523.25,  // C5 bell chime
        SpeakerTestChannel.FrontLeft => 440.0, // A4 bell chime
        SpeakerTestChannel.FrontRight => 554.37, // C#5 bell chime
        SpeakerTestChannel.RearLeft => 329.63, // E4 bell chime
        SpeakerTestChannel.RearRight => 392.00, // G4 bell chime
        SpeakerTestChannel.SideLeft => 493.88, // B4 bell chime
        SpeakerTestChannel.SideRight => 587.33, // D5 bell chime
        _ => 440.0
    };

    /// <summary>
    /// Synthesizes the mono test chime for one speaker channel at the given sample rate.
    /// </summary>
    public static float[] SynthesizeChannelChime(SpeakerTestChannel channel, int sampleRate, double durationSeconds = 0.70)
    {
        double freqHz = GetChannelToneFrequencyHz(channel);
        bool isChord = channel == SpeakerTestChannel.AllStereoSweep;
        int totalFrames = (int)(sampleRate * durationSeconds);
        var samples = new float[totalFrames];

        for (int n = 0; n < totalFrames; n++)
        {
            double t = (double)n / sampleRate;
            // Smooth attack (15ms) and exponential decay envelope
            double attack = Math.Min(1.0, t / 0.015);
            double decay = Math.Exp(-3.2 * t / durationSeconds);
            double env = attack * decay;

            double sample;
            if (isChord)
            {
                // Rich A-major arpeggio + sub bass to test full 31Hz..16kHz EQ spectrum
                sample = 0.30 * Math.Sin(2 * Math.PI * 62.0 * t)
                       + 0.30 * Math.Sin(2 * Math.PI * 440.0 * t)
                       + 0.22 * Math.Sin(2 * Math.PI * 554.37 * t)
                       + 0.18 * Math.Sin(2 * Math.PI * 659.25 * t)
                       + 0.12 * Math.Sin(2 * Math.PI * 3520.0 * t);
            }
            else if (freqHz < 100.0)
            {
                // Subwoofer tone with gentle 2nd harmonic
                sample = 0.75 * Math.Sin(2 * Math.PI * freqHz * t)
                       + 0.25 * Math.Sin(2 * Math.PI * (freqHz * 2.0) * t);
            }
            else
            {
                // Studio chime with warm harmonics
                sample = 0.65 * Math.Sin(2 * Math.PI * freqHz * t)
                       + 0.22 * Math.Sin(2 * Math.PI * (freqHz * 2.0) * t)
                       + 0.10 * Math.Sin(2 * Math.PI * (freqHz * 3.0) * t);
            }

            samples[n] = (float)Math.Clamp(sample * env * 0.72, -1.0, 1.0);
        }

        return samples;
    }

    /// <summary>
    /// Renders the channel test chime as interleaved multichannel frames for a WASAPI mix format.
    /// Only the channel slot(s) resolved for <paramref name="channel"/> carry signal; all other slots are
    /// silence, so the tone is reproduced by that specific physical speaker instead of the front stereo pair.
    /// </summary>
    public static byte[] RenderChannelChimeFrames(
        SpeakerTestChannel channel,
        uint channelMask,
        int sampleRate,
        int bytesPerSample,
        bool isFloat,
        double durationSeconds = 0.70)
    {
        int channels = CountChannelsInMask(channelMask);
        if (channels <= 0 || sampleRate <= 0 || (bytesPerSample != 2 && bytesPerSample != 3 && bytesPerSample != 4) || (isFloat && bytesPerSample != 4))
            return Array.Empty<byte>();

        int[] targets = ResolveOutputChannelIndices(channelMask, channel);
        if (targets.Length == 0)
            return Array.Empty<byte>();

        float[] mono = SynthesizeChannelChime(channel, sampleRate, durationSeconds);

        // Same headroom as the old stereo chime: a single dedicated speaker plays at unity; the
        // "All Channels" chord and stereo fallbacks (two channels at once) play at 0.8.
        double gain = channel == SpeakerTestChannel.AllStereoSweep || targets.Length > 1 ? 0.8 : 1.0;
        int blockAlign = channels * bytesPerSample;
        byte[] buffer = new byte[mono.Length * blockAlign];

        for (int n = 0; n < mono.Length; n++)
        {
            float value = (float)(mono[n] * gain);
            int frameOffset = n * blockAlign;
            foreach (int ch in targets)
            {
                int offset = frameOffset + ch * bytesPerSample;
                if (isFloat)
                {
                    int bits = BitConverter.SingleToInt32Bits(value);
                    buffer[offset] = (byte)(bits & 0xFF);
                    buffer[offset + 1] = (byte)((bits >> 8) & 0xFF);
                    buffer[offset + 2] = (byte)((bits >> 16) & 0xFF);
                    buffer[offset + 3] = (byte)((bits >> 24) & 0xFF);
                }
                else if (bytesPerSample == 2)
                {
                    short s = (short)Math.Clamp(value * 32767.0, short.MinValue, short.MaxValue);
                    buffer[offset] = (byte)(s & 0xFF);
                    buffer[offset + 1] = (byte)((s >> 8) & 0xFF);
                }
                else if (bytesPerSample == 3)
                {
                    int v = (int)Math.Clamp(value * 8388607.0, -8388608.0, 8388607.0);
                    buffer[offset] = (byte)(v & 0xFF);
                    buffer[offset + 1] = (byte)((v >> 8) & 0xFF);
                    buffer[offset + 2] = (byte)((v >> 16) & 0xFF);
                }
                else
                {
                    int v = (int)Math.Clamp(value * 2147483647.0, -2147483648.0, 2147483647.0);
                    buffer[offset] = (byte)(v & 0xFF);
                    buffer[offset + 1] = (byte)((v >> 8) & 0xFF);
                    buffer[offset + 2] = (byte)((v >> 16) & 0xFF);
                    buffer[offset + 3] = (byte)((v >> 24) & 0xFF);
                }
            }
        }

        return buffer;
    }

    private static string SpeakerDisplayName(SpeakerTestChannel channel) => channel switch
    {
        SpeakerTestChannel.FrontLeft => "Front Left",
        SpeakerTestChannel.FrontRight => "Front Right",
        SpeakerTestChannel.Center => "Center",
        SpeakerTestChannel.Subwoofer => "Subwoofer",
        SpeakerTestChannel.RearLeft => "Rear Left",
        SpeakerTestChannel.RearRight => "Rear Right",
        SpeakerTestChannel.SideLeft => "Side Left",
        SpeakerTestChannel.SideRight => "Side Right",
        _ => channel.ToString()
    };

    public Task PlayChannelTestToneAsync(SpeakerTestChannel channel, string? endpointId = null)
    {
        return Task.Run(() =>
        {
            CancelActiveChannelTone();
            try
            {
                PlaySound(null, IntPtr.Zero, 0);
            }
            catch
            {
            }

            var cts = new CancellationTokenSource();
            lock (_channelToneLock)
            {
                _channelToneCts = cts;
            }

            try
            {
                _lastChannelTestStatus = string.Empty;
                bool played = TryPlayChannelToneViaWasapi(channel, endpointId, cts.Token);
                if (!played && !cts.IsCancellationRequested)
                {
                    // WASAPI shared render is unavailable (for example no active endpoint): fall back
                    // to the legacy stereo winmm chime so the button still gives audible feedback.
                    PlayChannelToneStereoFallback(channel);
                    _lastChannelTestStatus = $"Played {SpeakerDisplayName(channel)} chime in stereo (WASAPI multichannel output unavailable).";
                }
            }
            finally
            {
                lock (_channelToneLock)
                {
                    if (ReferenceEquals(_channelToneCts, cts))
                        _channelToneCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void PlayChannelToneStereoFallback(SpeakerTestChannel channel)
    {
        double freqHz = GetChannelToneFrequencyHz(channel);
        double leftGain = channel switch
        {
            SpeakerTestChannel.FrontLeft or SpeakerTestChannel.RearLeft or SpeakerTestChannel.SideLeft => 1.0,
            SpeakerTestChannel.FrontRight or SpeakerTestChannel.RearRight or SpeakerTestChannel.SideRight => 0.0,
            _ => 0.8
        };
        double rightGain = channel switch
        {
            SpeakerTestChannel.FrontRight or SpeakerTestChannel.RearRight or SpeakerTestChannel.SideRight => 1.0,
            SpeakerTestChannel.FrontLeft or SpeakerTestChannel.RearLeft or SpeakerTestChannel.SideLeft => 0.0,
            _ => 0.8
        };

        _activeWavBuffer = GenerateStereoTestChimeWav(freqHz, 0.70, leftGain, rightGain, channel == SpeakerTestChannel.AllStereoSweep);
        PlaySound(_activeWavBuffer, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
    }

    private bool TryPlayChannelToneViaWasapi(SpeakerTestChannel channel, string? endpointId, CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        IntPtr pMixFormat = IntPtr.Zero;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = -1;

            if (!string.IsNullOrWhiteSpace(endpointId))
                hr = enumerator.GetDevice(endpointId, out device);

            if (hr != 0 || device == null)
                hr = enumerator.GetDefaultAudioEndpoint(0, 1, out device); // eRender, eMultimedia

            if (hr != 0 || device == null)
                return false;

            Guid iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, 23, IntPtr.Zero, out object oClient);
            audioClient = oClient as IAudioClient;
            if (hr != 0 || audioClient == null)
                return false;

            hr = audioClient.GetMixFormat(out pMixFormat);
            if (hr != 0 || pMixFormat == IntPtr.Zero)
                return false;

            ushort formatTag = (ushort)Marshal.ReadInt16(pMixFormat, 0);
            int channels = Marshal.ReadInt16(pMixFormat, 2);
            int sampleRate = Marshal.ReadInt32(pMixFormat, 4);
            int blockAlign = (ushort)Marshal.ReadInt16(pMixFormat, 12);
            int bytesPerSample = channels > 0 ? blockAlign / channels : 0;
            uint channelMask = 0;
            bool isFloat = formatTag == 3;

            if (formatTag == 0xFFFE)
            {
                int cbSize = Marshal.ReadInt16(pMixFormat, 16);
                if (cbSize < 22)
                    return false; // truncated WAVEFORMATEXTENSIBLE
                channelMask = unchecked((uint)Marshal.ReadInt32(pMixFormat, 20));
                byte[] guidBytes = new byte[16];
                Marshal.Copy(IntPtr.Add(pMixFormat, 24), guidBytes, 0, 16);
                isFloat = new Guid(guidBytes) == KsDataFormatSubtypeIeeeFloat;
            }

            if (channels <= 0 || channels > 8 || sampleRate <= 0 || blockAlign <= 0)
                return false;

            if (channelMask == 0)
                channelMask = DefaultChannelMaskForChannelCount(channels);
            if (channelMask == 0 || CountChannelsInMask(channelMask) != channels)
                return false;
            if (isFloat && bytesPerSample != 4)
                return false;
            if (!isFloat && bytesPerSample != 2 && bytesPerSample != 3 && bytesPerSample != 4)
                return false;

            int[] targets = ResolveOutputChannelIndices(channelMask, channel);
            if (targets.Length == 0)
                return false;

            byte[] frames = RenderChannelChimeFrames(channel, channelMask, sampleRate, bytesPerSample, isFloat);
            if (frames.Length == 0)
                return false;

            // Shared-mode stream using the endpoint's own mix format (exact channel count, mask, rate, sample type).
            hr = audioClient.Initialize(0, 0, 1_000_000, 0, pMixFormat, IntPtr.Zero);
            if (hr != 0)
                return false;

            Guid iidRender = IidAudioRenderClient;
            hr = audioClient.GetService(ref iidRender, out object oRender);
            renderClient = oRender as IAudioRenderClient;
            if (hr != 0 || renderClient == null)
                return false;

            hr = audioClient.GetBufferSize(out uint bufferFrames);
            if (hr != 0 || bufferFrames == 0)
                return false;

            hr = audioClient.Start();
            if (hr != 0)
                return false;

            int totalFrames = frames.Length / blockAlign;
            int writtenFrames = 0;

            while (writtenFrames < totalFrames && !ct.IsCancellationRequested)
            {
                hr = audioClient.GetCurrentPadding(out uint padding);
                if (hr != 0)
                    break;

                uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                if (available == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                int toWrite = (int)Math.Min(available, (uint)(totalFrames - writtenFrames));
                hr = renderClient.GetBuffer((uint)toWrite, out IntPtr pData);
                if (hr != 0 || pData == IntPtr.Zero)
                    break;

                Marshal.Copy(frames, writtenFrames * blockAlign, pData, toWrite * blockAlign);
                renderClient.ReleaseBuffer((uint)toWrite, 0);
                writtenFrames += toWrite;
            }

            // Let the audio engine finish rendering what is already queued before stopping the client.
            if (writtenFrames > 0 && !ct.IsCancellationRequested)
            {
                int waitedMs = 0;
                while (waitedMs < 1500 && !ct.IsCancellationRequested)
                {
                    hr = audioClient.GetCurrentPadding(out uint padding);
                    if (hr != 0 || padding == 0)
                        break;
                    Thread.Sleep(10);
                    waitedMs += 10;
                }
            }

            try
            {
                audioClient.Stop();
            }
            catch
            {
            }

            if (writtenFrames <= 0)
                return false;

            bool mappedNearest = IndexOfChannelBit(channelMask, ChannelBitForSpeaker(channel)) < 0;
            _lastChannelTestStatus = FormatChannelTestStatus(channel, channelMask, channels, targets, mappedNearest);

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pMixFormat != IntPtr.Zero)
                Marshal.FreeCoTaskMem(pMixFormat);
            ReleaseComObjectSafe(renderClient);
            ReleaseComObjectSafe(audioClient);
            ReleaseComObjectSafe(device);
            ReleaseComObjectSafe(enumerator);
        }
    }

    /// <summary>
    /// Formats a clear status-bar description of which WASAPI output channel slot(s) received the test chime.
    /// </summary>
    public static string FormatChannelTestStatus(
        SpeakerTestChannel channel,
        uint channelMask,
        int channels,
        int[] targets,
        bool mappedNearest)
    {
        string layout = channelMask switch
        {
            0x3u => "stereo",
            0x33u => "quad",
            0x3Fu => "5.1 surround",
            0x60Fu => "5.1 surround side",
            0x63Fu => "7.1 surround",
            _ => $"0x{channelMask:X} layout"
        };

        if (channel == SpeakerTestChannel.AllStereoSweep)
        {
            return $"Played test chord on all {channels} output channels ({layout}).";
        }

        string slotText = targets.Length switch
        {
            0 => "no output channel",
            1 => $"output channel {targets[0] + 1} of {channels}",
            2 => $"output channels {targets[0] + 1} & {targets[1] + 1} of {channels}",
            _ => $"output channels {string.Join(", ", Array.ConvertAll(targets, t => (t + 1).ToString()))} of {channels}"
        };

        if (mappedNearest)
        {
            return $"Played {SpeakerDisplayName(channel)} on {slotText} ({layout}; this layout has no separate channel for it, so the nearest surround/centre channel was used).";
        }

        return $"Played {SpeakerDisplayName(channel)} on {slotText} ({layout}).";
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.ReleaseComObject(comObj);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Plays a smooth logarithmic sine sweep from <paramref name="startHz"/> to <paramref name="endHz"/>
    /// to audition full speaker, room, and hi-res DAC frequency response (up to 48 kHz at 96/192 kHz Windows output).
    /// </summary>
    public Task PlayFrequencySweepAsync(double startHz, double endHz, double durationSeconds = 10.0, int sampleRate = 96000)
    {
        return Task.Run(() =>
        {
            CancelActiveChannelTone();
            int sr = Math.Clamp(sampleRate, 44100, 192000);
            if (endHz > 22000.0 && sr < 96000)
                sr = 96000;
            _activeWavBuffer = GenerateLogFrequencySweepWav(startHz, endHz, durationSeconds, sr);
            PlaySound(_activeWavBuffer, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        });
    }

    /// <summary>
    /// Plays a pure clean sine reference tone at any target frequency (5 Hz – 48,000 Hz).
    /// </summary>
    public Task PlayPureToneAsync(double freqHz, double durationSeconds = 2.5, int sampleRate = 96000)
    {
        return Task.Run(() =>
        {
            CancelActiveChannelTone();
            int sr = Math.Clamp(sampleRate, 44100, 192000);
            if (freqHz > 22000.0 && sr < 96000)
                sr = 96000;
            _activeWavBuffer = GeneratePureToneWav(freqHz, durationSeconds, sr);
            PlaySound(_activeWavBuffer, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        });
    }

    /// <summary>
    /// Plays studio-calibrated Pink Noise (-3 dB/octave, flat per octave) or full-bandwidth White Noise.
    /// </summary>
    public Task PlayNoiseAsync(bool pinkNoise, double durationSeconds = 6.0, int sampleRate = 96000)
    {
        return Task.Run(() =>
        {
            CancelActiveChannelTone();
            int sr = Math.Clamp(sampleRate, 44100, 192000);
            _activeWavBuffer = GenerateNoiseWav(pinkNoise, durationSeconds, sr);
            PlaySound(_activeWavBuffer, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        });
    }

    public static byte[] GenerateLogFrequencySweepWav(double startHz, double endHz, double durationSeconds, int sampleRate = 96000)
    {
        double f0 = Math.Clamp(startHz, 1.0, sampleRate * 0.49);
        double f1 = Math.Clamp(endHz, f0 + 1.0, sampleRate * 0.495);
        double dur = Math.Clamp(durationSeconds, 1.0, 30.0);

        int totalFrames = (int)(sampleRate * dur);
        double k = Math.Log(f1 / f0);
        double phaseCoeff = 2.0 * Math.PI * f0 * dur / k;

        return WriteStereoPcm16Wav(sampleRate, totalFrames, (n, _) =>
        {
            double t = (double)n / sampleRate;
            double fadeIn = Math.Min(1.0, t / 0.04);
            double fadeOut = Math.Min(1.0, (dur - t) / 0.06);
            double env = Math.Clamp(fadeIn * fadeOut, 0.0, 1.0);
            double phase = phaseCoeff * (Math.Exp(k * t / dur) - 1.0);
            double s = Math.Sin(phase) * env * 0.42;
            return (s, s);
        });
    }

    public static byte[] GeneratePureToneWav(double freqHz, double durationSeconds, int sampleRate = 96000)
    {
        double f = Math.Clamp(freqHz, 1.0, sampleRate * 0.495);
        double dur = Math.Clamp(durationSeconds, 0.25, 15.0);
        int totalFrames = (int)(sampleRate * dur);

        return WriteStereoPcm16Wav(sampleRate, totalFrames, (n, _) =>
        {
            double t = (double)n / sampleRate;
            double fadeIn = Math.Min(1.0, t / 0.025);
            double fadeOut = Math.Min(1.0, (dur - t) / 0.04);
            double env = Math.Clamp(fadeIn * fadeOut, 0.0, 1.0);
            double s = Math.Sin(2.0 * Math.PI * f * t) * env * 0.42;
            return (s, s);
        });
    }

    public static byte[] GenerateNoiseWav(bool pinkNoise, double durationSeconds, int sampleRate = 96000)
    {
        double dur = Math.Clamp(durationSeconds, 0.5, 20.0);
        int totalFrames = (int)(sampleRate * dur);
        var rng = new Random(1337);

        // Paul Kellet's high-accuracy -3 dB/octave Pink Noise filter state (stereo uncorrelated!)
        double b0L = 0, b1L = 0, b2L = 0, b3L = 0, b4L = 0, b5L = 0, b6L = 0;
        double b0R = 0, b1R = 0, b2R = 0, b3R = 0, b4R = 0, b5R = 0, b6R = 0;

        return WriteStereoPcm16Wav(sampleRate, totalFrames, (n, _) =>
        {
            double t = (double)n / sampleRate;
            double fadeIn = Math.Min(1.0, t / 0.05);
            double fadeOut = Math.Min(1.0, (dur - t) / 0.08);
            double env = Math.Clamp(fadeIn * fadeOut, 0.0, 1.0);

            double wL = rng.NextDouble() * 2.0 - 1.0;
            double wR = rng.NextDouble() * 2.0 - 1.0;

            if (!pinkNoise)
            {
                return (wL * env * 0.22, wR * env * 0.22);
            }

            b0L = 0.99886 * b0L + wL * 0.0555179;
            b1L = 0.99332 * b1L + wL * 0.0750759;
            b2L = 0.96900 * b2L + wL * 0.1538520;
            b3L = 0.86650 * b3L + wL * 0.3104856;
            b4L = 0.55000 * b4L + wL * 0.5329522;
            b5L = -0.7616 * b5L - wL * 0.0168980;
            double pL = (b0L + b1L + b2L + b3L + b4L + b5L + b6L + wL * 0.5362) * 0.06;
            b6L = wL * 0.115926;

            b0R = 0.99886 * b0R + wR * 0.0555179;
            b1R = 0.99332 * b1R + wR * 0.0750759;
            b2R = 0.96900 * b2R + wR * 0.1538520;
            b3R = 0.86650 * b3R + wR * 0.3104856;
            b4R = 0.55000 * b4R + wR * 0.5329522;
            b5R = -0.7616 * b5R - wR * 0.0168980;
            double pR = (b0R + b1R + b2R + b3R + b4R + b5R + b6R + wR * 0.5362) * 0.06;
            b6R = wR * 0.115926;

            return (Math.Clamp(pL, -1.0, 1.0) * env, Math.Clamp(pR, -1.0, 1.0) * env);
        });
    }

    private static byte[] WriteStereoPcm16Wav(int sampleRate, int totalFrames, Func<int, int, (double left, double right)> generator)
    {
        const short channels = 2;
        const short bitsPerSample = 16;
        int dataBytes = totalFrames * channels * (bitsPerSample / 8);

        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);

        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);

        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int n = 0; n < totalFrames; n++)
        {
            var (l, r) = generator(n, totalFrames);
            short sL = (short)Math.Clamp(l * 32767.0, short.MinValue, short.MaxValue);
            short sR = (short)Math.Clamp(r * 32767.0, short.MinValue, short.MaxValue);
            bw.Write(sL);
            bw.Write(sR);
        }

        return ms.ToArray();
    }

    private static byte[] GenerateStereoTestChimeWav(double baseFreqHz, double durationSeconds, double leftGain, double rightGain, bool isChord)
    {
        const int sampleRate = 48000;
        const short channels = 2;
        const short bitsPerSample = 16;
        int totalFrames = (int)(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * (bitsPerSample / 8);

        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // RIFF header
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);

        // fmt chunk
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);

        // data chunk
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int n = 0; n < totalFrames; n++)
        {
            double t = (double)n / sampleRate;
            // Smooth attack (15ms) and exponential decay envelope
            double attack = Math.Min(1.0, t / 0.015);
            double decay = Math.Exp(-3.2 * t / durationSeconds);
            double env = attack * decay;

            double sample;
            if (isChord)
            {
                // Rich A-major arpeggio + sub bass to test full 31Hz..16kHz EQ spectrum
                sample = 0.30 * Math.Sin(2 * Math.PI * 62.0 * t)
                       + 0.30 * Math.Sin(2 * Math.PI * 440.0 * t)
                       + 0.22 * Math.Sin(2 * Math.PI * 554.37 * t)
                       + 0.18 * Math.Sin(2 * Math.PI * 659.25 * t)
                       + 0.12 * Math.Sin(2 * Math.PI * 3520.0 * t);
            }
            else if (baseFreqHz < 100.0)
            {
                // Subwoofer tone with gentle 2nd harmonic
                sample = 0.75 * Math.Sin(2 * Math.PI * baseFreqHz * t)
                       + 0.25 * Math.Sin(2 * Math.PI * (baseFreqHz * 2.0) * t);
            }
            else
            {
                // Studio chime with warm harmonics
                sample = 0.65 * Math.Sin(2 * Math.PI * baseFreqHz * t)
                       + 0.22 * Math.Sin(2 * Math.PI * (baseFreqHz * 2.0) * t)
                       + 0.10 * Math.Sin(2 * Math.PI * (baseFreqHz * 3.0) * t);
            }

            double val = sample * env * 0.72;
            short sL = (short)Math.Clamp(val * leftGain * 32767.0, short.MinValue, short.MaxValue);
            short sR = (short)Math.Clamp(val * rightGain * 32767.0, short.MinValue, short.MaxValue);

            bw.Write(sL);
            bw.Write(sR);
        }

        return ms.ToArray();
    }
}
