using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NAudio.Wave;

namespace DaeMusicas
{
    /// <summary>
    /// Equalizador de volume: mede o volume percebido de cada música (LUFS, como na ITU-R BS.1770)
    /// e calcula o ganho para todas tocarem na mesma média. Os arquivos não são alterados.
    /// </summary>
    public static class Loudness
    {
        // Baixo o bastante para as músicas mais fracas alcançarem sem estourar o pico.
        public const double Target = -21;
        private const double MaxBoost = 4; // +12 dB, para não amplificar chiado de faixa quase muda

        public static float Gain(Track track)
        {
            if (track?.Lufs is not { } lufs) return 1f;
            var gain = Math.Pow(10, (Target - lufs) / 20);
            // Ao aumentar uma música baixa, não deixa o pico estourar.
            var ceiling = track.Peak > 0 ? Math.Max(1, 0.99 / track.Peak) : 1;
            return (float)Math.Min(gain, Math.Min(ceiling, MaxBoost));
        }

        private class Biquad
        {
            private readonly double _b0, _b1, _b2, _a1, _a2;
            private double _z1, _z2;

            public Biquad(double b0, double b1, double b2, double a1, double a2) => (_b0, _b1, _b2, _a1, _a2) = (b0, b1, b2, a1, a2);

            public double Process(double x)
            {
                var y = _b0 * x + _z1;
                _z1 = _b1 * x - _a1 * y + _z2;
                _z2 = _b2 * x - _a2 * y;
                return y;
            }
        }

        // Filtro "K": imita a sensibilidade do ouvido.
        private static (Biquad Shelf, Biquad HighPass) KWeighting(int rate)
        {
            var k = Math.Tan(Math.PI * 1681.9744509555319 / rate);
            const double q = 0.7071752369554193;
            var vh = Math.Pow(10, 3.99984385397 / 20);
            var vb = Math.Pow(vh, 0.4996667741545416);
            var a0 = 1 + k / q + k * k;
            var shelf = new Biquad((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
                2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);

            k = Math.Tan(Math.PI * 38.13547087613982 / rate);
            const double q2 = 0.5003270373253953;
            a0 = 1 + k / q2 + k * k;
            var highPass = new Biquad(1, -2, 1, 2 * (k * k - 1) / a0, (1 - k / q2 + k * k) / a0);
            return (shelf, highPass);
        }

        public static (double Lufs, double Peak) Measure(string path, CancellationToken cancel)
        {
            using var reader = AudioEngine.OpenReader(path);
            var source = reader.ToSampleProvider();
            var channels = source.WaveFormat.Channels;
            var rate = source.WaveFormat.SampleRate;
            var measured = Math.Min(channels, 2);
            var filters = Enumerable.Range(0, measured).Select(_ => KWeighting(rate)).ToArray();

            var buffer = new float[rate * channels / 2];
            var hop = rate / 10; // 100 ms
            var hops = new List<double>();
            double sum = 0, peak = 0;
            var frames = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                for (var i = 0; i + channels <= read; i += channels)
                {
                    for (var c = 0; c < channels; c++) peak = Math.Max(peak, Math.Abs(buffer[i + c]));
                    for (var c = 0; c < measured; c++)
                    {
                        var y = filters[c].HighPass.Process(filters[c].Shelf.Process(buffer[i + c]));
                        // Mono sai nos dois alto-falantes, então conta em dobro.
                        sum += y * y * (channels == 1 ? 2 : 1);
                    }
                    if (++frames == hop)
                    {
                        hops.Add(sum / hop);
                        sum = 0;
                        frames = 0;
                    }
                }
            }

            // Blocos de 400 ms; ignora silêncio e trechos muito mais baixos que o resto.
            var blocks = new List<double>();
            for (var i = 3; i < hops.Count; i++) blocks.Add((hops[i] + hops[i - 1] + hops[i - 2] + hops[i - 3]) / 4);
            static double ToLufs(double power) => -0.691 + 10 * Math.Log10(power);
            var audible = blocks.Where(p => p > 0 && ToLufs(p) > -70).ToList();
            if (audible.Count == 0) return (Target, peak); // faixa muda: não mexe
            var gate = ToLufs(audible.Average()) - 10;
            return (ToLufs(audible.Where(p => ToLufs(p) > gate).Average()), peak);
        }
    }
}
