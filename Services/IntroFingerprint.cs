using System;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// The sound as a picture: every 23 ms, the loudness (in decibels) of 33 frequency bands between 300 and 2000 Hz.
    /// A 3 second clip already gives more than a hundred such columns. <see cref="Audible"/> is false where there is
    /// only silence, which says nothing.
    /// </summary>
    public sealed class IntroFingerprint
    {
        public const int SampleRate = 5512;
        private const int FrameLength = 2048;
        private const int Hop = 128;
        public const int Bands = 33;
        private const double LowHz = 300;
        private const double HighHz = 2000;

        /// <summary>Bands quieter than this much under the loudest one are all "nothing" (their noise is not compared)</summary>
        private const float RangeDecibels = 60;

        /// <summary>Mean square of a frame (16-bit samples) below which it counts as silence (about -60 dBFS)</summary>
        private const double SilenceEnergy = 33.0 * 33.0;

        public const double HopSeconds = Hop / (double)SampleRate;

        private static readonly float[] Window = CreateWindow();
        private static readonly int[] BandEdges = CreateBandEdges();
        private static readonly int[] Reversed = CreateBitReversal();
        private static readonly float[] Cosines = CreateTwiddles(true);
        private static readonly float[] Sines = CreateTwiddles(false);

        private IntroFingerprint(float[] levels, bool[] audible)
        {
            Levels = levels;
            Audible = audible;
        }

        /// <summary>Level of band b in frame f at index f × Bands + b</summary>
        public float[] Levels { get; }

        public bool[] Audible { get; }

        public int Frames => Audible.Length;

        /// <summary>Fingerprint of mono samples at <see cref="SampleRate"/>; frame i starts at i × HopSeconds</summary>
        public static IntroFingerprint Compute(short[] samples)
        {
            var frames = samples == null || samples.Length < FrameLength ? 0 : ((samples.Length - FrameLength) / Hop) + 1;
            var levels = new float[frames * Bands];
            var audible = new bool[frames];
            var real = new float[FrameLength];
            var imaginary = new float[FrameLength];
            var loudest = float.MinValue;

            for (var frame = 0; frame < frames; frame++)
            {
                var start = frame * Hop;
                double square = 0;
                for (var i = 0; i < FrameLength; i++)
                {
                    float sample = samples[start + i];
                    square += sample * sample;
                    real[Reversed[i]] = sample * Window[i];
                    imaginary[i] = 0;
                }

                Transform(real, imaginary);
                for (var band = 0; band < Bands; band++)
                {
                    float energy = 0;
                    for (var bin = BandEdges[band]; bin < BandEdges[band + 1]; bin++)
                    {
                        energy += (real[bin] * real[bin]) + (imaginary[bin] * imaginary[bin]);
                    }

                    var level = 10 * MathF.Log10(energy + 1);
                    levels[(frame * Bands) + band] = level;
                    loudest = Math.Max(loudest, level);
                }

                audible[frame] = square / FrameLength > SilenceEnergy;
            }

            for (var i = 0; i < levels.Length; i++)
            {
                levels[i] = Math.Max(levels[i], loudest - RangeDecibels);
            }

            return new IntroFingerprint(levels, audible);
        }

        /// <summary>In-place radix-2 FFT of data already in bit-reversed order</summary>
        private static void Transform(float[] real, float[] imaginary)
        {
            for (var size = 2; size <= FrameLength; size <<= 1)
            {
                var half = size >> 1;
                var step = FrameLength / size;
                for (var start = 0; start < FrameLength; start += size)
                {
                    for (int i = start, k = 0; i < start + half; i++, k += step)
                    {
                        var j = i + half;
                        var tr = (real[j] * Cosines[k]) - (imaginary[j] * Sines[k]);
                        var ti = (real[j] * Sines[k]) + (imaginary[j] * Cosines[k]);
                        real[j] = real[i] - tr;
                        imaginary[j] = imaginary[i] - ti;
                        real[i] += tr;
                        imaginary[i] += ti;
                    }
                }
            }
        }

        private static float[] CreateWindow()
        {
            var window = new float[FrameLength];
            for (var i = 0; i < FrameLength; i++)
            {
                window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * i / (FrameLength - 1))));
            }

            return window;
        }

        /// <summary>First FFT bin of each band, spaced evenly on a logarithmic frequency scale</summary>
        private static int[] CreateBandEdges()
        {
            var edges = new int[Bands + 1];
            for (var i = 0; i <= Bands; i++)
            {
                var hertz = LowHz * Math.Pow(HighHz / LowHz, i / (double)Bands);
                edges[i] = (int)Math.Round(hertz * FrameLength / SampleRate);
            }

            return edges;
        }

        private static int[] CreateBitReversal()
        {
            var bits = (int)Math.Log2(FrameLength);
            var reversed = new int[FrameLength];
            for (var i = 0; i < FrameLength; i++)
            {
                for (var b = 0; b < bits; b++)
                {
                    reversed[i] |= ((i >> b) & 1) << (bits - 1 - b);
                }
            }

            return reversed;
        }

        private static float[] CreateTwiddles(bool cosine)
        {
            var values = new float[FrameLength / 2];
            for (var k = 0; k < values.Length; k++)
            {
                var angle = -2 * Math.PI * k / FrameLength;
                values[k] = (float)(cosine ? Math.Cos(angle) : Math.Sin(angle));
            }

            return values;
        }
    }
}
