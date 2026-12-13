using System;
using NAudio.Wave;

namespace DaeMusicas
{
    /// <summary>Volume que chega ao valor novo aos poucos, sem salto no meio da música.</summary>
    public class RampVolume : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly object _lock = new();
        private float _current, _target, _step;

        public RampVolume(ISampleProvider source, float volume)
        {
            _source = source;
            _current = _target = volume;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public void Set(float volume, int rampMs)
        {
            lock (_lock)
            {
                _target = volume;
                var frames = Math.Max(1, (long)WaveFormat.SampleRate * rampMs / 1000);
                _step = (_target - _current) / frames;
                if (rampMs <= 0) _current = _target;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _source.Read(buffer, offset, count);
            var channels = WaveFormat.Channels;
            lock (_lock)
            {
                for (var i = 0; i < read; i++)
                {
                    // Um passo por instante de som, igual em todos os canais.
                    if (i % channels == 0 && _current != _target)
                        _current = Math.Abs(_target - _current) <= Math.Abs(_step) ? _target : _current + _step;
                    buffer[offset + i] *= _current;
                }
            }
            return read;
        }
    }
}
