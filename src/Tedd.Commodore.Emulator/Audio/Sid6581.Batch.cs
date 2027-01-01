using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif

namespace Tedd.Commodore.Emulator.Audio;

/// <summary>
/// The batch path of the SID: many cycles with constant registers in one call. It gives exactly the samples and the
/// state of the same number of <see cref="Clock"/> calls, because it does the same single precision operations in the
/// same order; only the loops are turned around (one voice, eight cycles at a time).
/// </summary>
public sealed partial class Sid6581
{
#if NET8_0_OR_GREATER
    /// <summary>Largest block of <see cref="RenderBlock"/> in cycles.</summary>
    private const int MaxBlock = 256;
    private const int BlockBuffer = MaxBlock + 8;   // the vector loops write whole vectors
#endif

    /// <summary>Runs <paramref name="output"/>.Length cycles and stores <see cref="Output"/> after each of them.</summary>
    internal void Run(Span<float> output)
    {
#if NET8_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated)
        {
            while (output.Length > 0)
            {
                int n = Math.Min(output.Length, MaxBlock);
                // A hard sync changes the phase of an oscillator: the block ends before it, Clock does the cycle.
                if (_wave0.Sync) n = Math.Min(n, _wave2.CyclesToMsbRise() - 1);
                if (_wave1.Sync) n = Math.Min(n, _wave0.CyclesToMsbRise() - 1);
                if (_wave2.Sync) n = Math.Min(n, _wave1.CyclesToMsbRise() - 1);
                if (n < 4)
                {
                    Clock();
                    output[0] = _output;
                    output = output.Slice(1);
                    continue;
                }
                RenderBlock(output.Slice(0, n));
                output = output.Slice(n);
            }
            return;
        }
#endif
        for (int i = 0; i < output.Length; i++)
        {
            Clock();
            output[i] = _output;
        }
    }

#if NET8_0_OR_GREATER
    /// <summary>The constants of one oscillator for a block: phase of the next eight cycles and the waveform parameters.</summary>
    private ref struct Voice
    {
        public Vector256<int> Phase, Step;
        public Vector256<int> RingPhase, RingStep;
        public Vector256<int> Pulse;
        public ref int Level;
        public ref int Noise;
        public int Waveform;
        public bool Active, PulseHigh;
    }

    [SkipLocalsInit]
    private void RenderBlock(Span<float> output)
    {
        int n = output.Length;
        Span<int> levels = stackalloc int[3 * BlockBuffer];
        Span<int> noise = stackalloc int[3 * BlockBuffer];
        Span<float> filterIn = stackalloc float[BlockBuffer];
        Span<float> direct = stackalloc float[BlockBuffer];
        Span<float> filtered = stackalloc float[BlockBuffer];

        Prepare(out Voice voice0, _wave0, _env0, levels.Slice(0, BlockBuffer), noise.Slice(0, BlockBuffer), n);
        Prepare(out Voice voice1, _wave1, _env1, levels.Slice(BlockBuffer, BlockBuffer), noise.Slice(BlockBuffer, BlockBuffer), n);
        Prepare(out Voice voice2, _wave2, _env2, levels.Slice(2 * BlockBuffer, BlockBuffer), noise.Slice(2 * BlockBuffer, BlockBuffer), n);
        // The ring modulation sources are read before the oscillators move on.
        _wave0.Advance(n);
        _wave1.Advance(n);
        _wave2.Advance(n);

        int filt = _filt;
        bool voice3Off = _voice3Off && (filt & FilterVoice3) == 0;
        if (voice3Off) voice2.Active = false;
        float external = ExternalInput;
        bool filterSilent = external == 0f || (filt & FilterExternal) == 0;
        if (voice0.Active && (filt & FilterVoice1) != 0 || voice1.Active && (filt & FilterVoice2) != 0 || voice2.Active && (filt & FilterVoice3) != 0)
            filterSilent = false;
        bool filterUsed = !filterSilent || _vbp != 0f || _vlp != 0f || _vhp != 0f;

        var route0 = Vector256.Create((filt & FilterVoice1) != 0 ? -1 : 0).AsSingle();
        var route1 = Vector256.Create((filt & FilterVoice2) != 0 ? -1 : 0).AsSingle();
        var route2 = Vector256.Create((filt & FilterVoice3) != 0 ? -1 : 0).AsSingle();
        var externalIn = Vector256.Create((filt & FilterExternal) != 0 ? external : 0f);
        var externalDirect = Vector256.Create((filt & FilterExternal) != 0 ? 0f : external);
        ref float inRef = ref MemoryMarshal.GetReference(filterIn);
        ref float directRef = ref MemoryMarshal.GetReference(direct);

        for (int i = 0; i < n; i += 8)
        {
            // A voice that is not routed to an input adds +0, which changes nothing: the sums start at +0.
            Vector256<float> vi = Vector256<float>.Zero, vnf = Vector256<float>.Zero;
            if (voice0.Active)
            {
                var v = Next(ref voice0, i);
                vi += v & route0;
                vnf += Vector256.AndNot(v, route0);
            }
            if (voice1.Active)
            {
                var v = Next(ref voice1, i);
                vi += v & route1;
                vnf += Vector256.AndNot(v, route1);
            }
            if (voice2.Active)
            {
                var v = Next(ref voice2, i);
                vi += v & route2;
                vnf += Vector256.AndNot(v, route2);
            }
            (vi + externalIn).StoreUnsafe(ref inRef, (nuint)i);
            (vnf + externalDirect).StoreUnsafe(ref directRef, (nuint)i);
        }

        var scale = Vector256.Create(_outputScale);
        var one = Vector256.Create(1f);
        ref float filteredRef = ref MemoryMarshal.GetReference(filtered);
        ref float outRef = ref MemoryMarshal.GetReference(output);
        int k = 0;
        if (filterUsed)
        {
            RunFilter(ref inRef, ref filteredRef, n);
            for (; k <= n - 8; k += 8)
            {
                var v = (Vector256.LoadUnsafe(ref directRef, (nuint)k) + Vector256.LoadUnsafe(ref filteredRef, (nuint)k)) * scale;
                Vector256.Min(Vector256.Max(v, -one), one).StoreUnsafe(ref outRef, (nuint)k);
            }
            for (; k < n; k++)
                output[k] = Math.Clamp((direct[k] + filtered[k]) * _outputScale, -1f, 1f);
        }
        else
        {
            for (; k <= n - 8; k += 8)
            {
                var v = Vector256.LoadUnsafe(ref directRef, (nuint)k) * scale;
                Vector256.Min(Vector256.Max(v, -one), one).StoreUnsafe(ref outRef, (nuint)k);
            }
            for (; k < n; k++)
                output[k] = Math.Clamp(direct[k] * _outputScale, -1f, 1f);
        }
        _output = output[n - 1];
    }

    /// <summary>Sets up the phase vectors of a voice and runs its envelope and its noise register for a block.</summary>
    private static void Prepare(out Voice voice, WaveformGenerator wave, EnvelopeGenerator envelope, Span<int> levels, Span<int> noise, int n)
    {
        voice = default;
        // With a level of 0 in all cycles the voice is silent.
        voice.Active = envelope.Run(levels, n);
        wave.RunNoise(noise, n, voice.Active && (wave.Waveform & 8) != 0);
        if (!voice.Active) return;

        voice.Level = ref MemoryMarshal.GetReference(levels);
        voice.Noise = ref MemoryMarshal.GetReference(noise);
        voice.Waveform = wave.Waveform;
        voice.PulseHigh = wave.Test;
        voice.Pulse = Vector256.Create(wave.Pw - 1);
        var index = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
        int frequency = wave.Test ? 0 : wave.Freq;
        voice.Phase = Vector256.Create(wave.Accumulator) + index * frequency;
        voice.Step = Vector256.Create(8 * frequency);
        if (wave.RingMod && (wave.Waveform & 1) != 0)
        {
            var source = wave.SyncSource;
            int sourceFrequency = source.Test ? 0 : source.Freq;
            voice.RingPhase = Vector256.Create(source.Accumulator) + index * sourceFrequency;
            voice.RingStep = Vector256.Create(8 * sourceFrequency);
        }
    }

    /// <summary>Eight cycles of a voice: (waveform - $800) * level, scaled. See <see cref="WaveformGenerator.Output"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Next(ref Voice voice, int i)
    {
        var phase = voice.Phase;
        voice.Phase = phase + voice.Step;
        var all = Vector256.Create(0xFFF);
        int waveform = voice.Waveform;
        Vector256<int> w;
        if (waveform == 2)
        {
            w = (phase >>> 12) & all;
        }
        else if (waveform == 4)
        {
            w = voice.PulseHigh ? all : Vector256.GreaterThan((phase >>> 12) & all, voice.Pulse) & all;
        }
        else if (waveform == 0)
        {
            w = Vector256<int>.Zero;
        }
        else
        {
            w = all;
            if ((waveform & 1) != 0)
            {
                // The ring phase is 0 without ring modulation: XOR has no effect then.
                var invert = ((phase ^ voice.RingPhase) << 8) >> 31;
                voice.RingPhase += voice.RingStep;
                w &= (phase ^ invert) >>> 11;
            }
            if ((waveform & 2) != 0) w &= phase >>> 12;
            if ((waveform & 4) != 0 && !voice.PulseHigh) w &= Vector256.GreaterThan((phase >>> 12) & all, voice.Pulse);
            if ((waveform & 8) != 0) w &= Vector256.LoadUnsafe(ref voice.Noise, (nuint)i);
        }
        w = (w - Vector256.Create(0x800)) * Vector256.LoadUnsafe(ref voice.Level, (nuint)i);
        return Vector256.ConvertToSingle(w) * Vector256.Create(VoiceScale);
    }

    /// <summary>The filter of <see cref="Clock"/> for a block; stores the sum of the selected filter outputs.</summary>
    private void RunFilter(ref float input, ref float output, int n)
    {
        float vbp = _vbp, vlp = _vlp, vhp = _vhp;
        float w0 = _w0, invQ = _invQ;
        var mode = Vector128.Create((_mode & 1) != 0 ? -1 : 0, (_mode & 2) != 0 ? -1 : 0, (_mode & 4) != 0 ? -1 : 0, 0).AsSingle();
        float low = mode.GetElement(0), band = mode.GetElement(1), high = mode.GetElement(2);
        for (int i = 0; i < n; i++)
        {
            float bp = vbp - w0 * vhp;
            float lp = vlp - w0 * vbp;
            float hp = bp * invQ - lp - Unsafe.Add(ref input, i);

            // The limits and the flush of very small values are branches: they do not lengthen the dependency chain.
            if (MathF.Abs(bp) < 1e-20f) bp = 0f;
            if (MathF.Abs(lp) < 1e-20f) lp = 0f;
            if (MathF.Abs(hp) < 1e-20f) hp = 0f;
            if (MathF.Abs(bp) > FilterStateLimit) bp = Math.Clamp(bp, -FilterStateLimit, FilterStateLimit);
            if (MathF.Abs(lp) > FilterStateLimit) lp = Math.Clamp(lp, -FilterStateLimit, FilterStateLimit);
            if (MathF.Abs(hp) > FilterStateLimit) hp = Math.Clamp(hp, -FilterStateLimit, FilterStateLimit);
            vbp = bp;
            vlp = lp;
            vhp = hp;

            // vf = 0 + lp + bp + hp; an output that is not selected adds +0.
            Unsafe.Add(ref output, i) = 0f + And(lp, low) + And(bp, band) + And(hp, high);
        }
        _vbp = vbp;
        _vlp = vlp;
        _vhp = vhp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float And(float value, float mask) =>
        (Vector128.CreateScalarUnsafe(value) & Vector128.CreateScalarUnsafe(mask)).ToScalar();

    private sealed partial class WaveformGenerator
    {
        /// <summary>Cycles until accumulator bit 23 rises (at least 1); a large number when it does not.</summary>
        public int CyclesToMsbRise()
        {
            if (Test || Freq == 0) return int.MaxValue;
            int distance = (Accumulator < 0x800000 ? 0x800000 : 0x1800000) - Accumulator;
            return (distance + Freq - 1) / Freq;
        }

        /// <summary>Moves the accumulator by <paramref name="n"/> cycles; the noise register is done by <see cref="RunNoise"/>.</summary>
        public void Advance(int n)
        {
            if (Test)
            {
                MsbRising = false;
                return;
            }
            int last = (Accumulator + (n - 1) * Freq) & 0xFFFFFF;
            Accumulator = (last + Freq) & 0xFFFFFF;
            MsbRising = (last & 0x800000) == 0 && (Accumulator & 0x800000) != 0;
        }

        /// <summary>
        /// Shifts the noise register for the next <paramref name="n"/> cycles (the accumulator stays) and stores the
        /// noise output of every cycle when <paramref name="store"/> is set.
        /// </summary>
        public void RunNoise(Span<int> output, int n, bool store)
        {
            if (Test || Freq == 0)
            {
                if (store) output.Slice(0, n).Fill(Noise());
                return;
            }
            // Bit 19 rises when the phase, moved by half a period, passes a multiple of 2^20.
            int phase = (Accumulator + 0x80000) & 0xFFFFF;
            int cycle = 0;
            while (true)
            {
                int toRise = (0x100000 - phase + Freq - 1) / Freq;       // the rise is in this cycle from here (1 = next)
                int rest = n - cycle;
                if (toRise > rest)
                {
                    if (store) output.Slice(cycle, rest).Fill(Noise());
                    return;
                }
                if (store) output.Slice(cycle, toRise - 1).Fill(Noise());
                int s = ShiftRegister;
                ShiftRegister = ((s << 1) & 0x7FFFFF) | (((s >> 22) ^ (s >> 17)) & 1);
                cycle += toRise;
                if (store) output[cycle - 1] = Noise();
                phase = (phase + toRise * Freq) & 0xFFFFF;
            }
        }
    }

    private sealed partial class EnvelopeGenerator
    {
        /// <summary>Clocks until the rate counter reaches its period (1 = the next clock), with the ADSR delay bug.</summary>
        private int CyclesToStep() =>
            _rateCounter < _ratePeriod ? _ratePeriod - _rateCounter : 0x7FFF - _rateCounter + _ratePeriod;

        /// <summary>
        /// Runs <paramref name="n"/> cycles and stores the level after each of them. Returns false when the level is 0
        /// in all cycles (nothing is stored then).
        /// </summary>
        public bool Run(Span<int> levels, int n)
        {
            int toStep = CyclesToStep();
            // The level does not move: only the two counters go round.
            if (_holdZero || _state == EnvState.DecaySustain && Level == SustainLevel * 0x11 && Level != 0)
            {
                if (n < toStep)
                {
                    Skip(n);
                }
                else
                {
                    int steps = 1;
                    int rest = n - toStep;
                    if (rest >= _ratePeriod)
                    {
                        int more = rest / _ratePeriod;
                        steps += more;
                        rest -= more * _ratePeriod;
                    }
                    _rateCounter = rest;
                    _exponentialCounter = _state == EnvState.Attack ? 0 : (_exponentialCounter + steps) % _exponentialPeriod;
                }
                if (Level == 0) return false;
                levels.Slice(0, n).Fill(Level);
                return true;
            }

            int cycle = 0;
            while (true)
            {
                int rest = n - cycle;
                if (toStep > rest)
                {
                    Skip(rest);
                    levels.Slice(cycle, rest).Fill(Level);
                    return true;
                }
                Skip(toStep - 1);
                levels.Slice(cycle, toStep - 1).Fill(Level);
                cycle += toStep;
                Clock();
                levels[cycle - 1] = Level;
                toStep = CyclesToStep();
            }
        }

        /// <summary>Counts clocks without a step.</summary>
        private void Skip(int n)
        {
            _rateCounter += n;
            if (_rateCounter >= 0x8000)
                _rateCounter -= 0x7FFF;
        }
    }
#endif
}
