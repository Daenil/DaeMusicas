using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DaeMusicas
{
    public record OutputDevice(string Id, string Name);

    /// <summary>
    /// Toca um arquivo em várias saídas ao mesmo tempo (um decodificador por saída).
    /// A posição vem de um cronômetro, que também vale quando o som sai só pelo overlay.
    /// </summary>
    public class AudioEngine : IDisposable
    {
        private class Voice
        {
            public WaveStream Reader;
            public VolumeSampleProvider Volume;
            public FadeInOutSampleProvider Fade;
            public WasapiOut Output;
            public bool Finished;

            public void Dispose()
            {
                try { Output?.Dispose(); } catch (Exception) { /* dispositivo já removido */ }
                Reader?.Dispose();
            }
        }

        private List<Voice> _voices = new();
        private readonly Stopwatch _clock = new();
        private TimeSpan _offset;
        private float _gain = 1f;

        public string Path { get; private set; }
        public TimeSpan Duration { get; private set; }
        public bool IsPlaying => _clock.IsRunning;
        public bool IsLoaded => Path != null;

        public TimeSpan Position
        {
            get
            {
                var p = _offset + _clock.Elapsed;
                return p > Duration ? Duration : p;
            }
        }

        public bool Ended =>
            IsPlaying && ((_voices.Count > 0 && _voices.All(v => v.Finished)) ||
                          _offset + _clock.Elapsed > Duration + TimeSpan.FromSeconds(_voices.Count > 0 ? 2 : 0));

        public static List<OutputDevice> Devices()
        {
            var list = new List<OutputDevice> { new("default", "Dispositivo padrão do Windows") };
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device) list.Add(new OutputDevice(device.ID, device.FriendlyName));
            }
            return list;
        }

        internal static WaveStream OpenReader(string path) =>
            System.IO.Path.GetExtension(path).Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                ? new VorbisWaveReader(path)
                : new AudioFileReader(path);

        /// <summary>Carrega o arquivo. Lança exceção se ele não puder ser lido.</summary>
        public void Load(string path, IReadOnlyCollection<string> deviceIds, float gain, int fadeMs, bool play, TimeSpan start = default)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Arquivo não encontrado", path);
            using (var probe = OpenReader(path)) Duration = probe.TotalTime;

            Stop(fadeMs);
            Path = path;
            _gain = gain;
            _offset = start;

            using var enumerator = new MMDeviceEnumerator();
            foreach (var id in deviceIds.Distinct())
            {
                Voice voice = new();
                try
                {
                    var device = id == "default"
                        ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                        : enumerator.GetDevice(id);
                    if (device.State != DeviceState.Active) continue;

                    voice.Reader = OpenReader(path);
                    if (start > TimeSpan.Zero) voice.Reader.CurrentTime = start;
                    voice.Volume = new VolumeSampleProvider(voice.Reader.ToSampleProvider()) { Volume = gain };
                    voice.Fade = new FadeInOutSampleProvider(voice.Volume, fadeMs > 0 && start == TimeSpan.Zero);
                    if (fadeMs > 0 && start == TimeSpan.Zero) voice.Fade.BeginFadeIn(fadeMs);
                    voice.Output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
                    voice.Output.Init(voice.Fade);
                    var captured = voice;
                    voice.Output.PlaybackStopped += (_, _) => captured.Finished = true;
                    _voices.Add(voice);
                }
                catch (Exception ex)
                {
                    App.Log($"Saída de áudio indisponível ({id}): {ex.Message}");
                    voice.Dispose();
                }
            }

            if (play) Play();
        }

        public void Play()
        {
            if (!IsLoaded) return;
            foreach (var v in _voices) { v.Finished = false; v.Output.Play(); }
            _clock.Start();
        }

        public void Pause()
        {
            foreach (var v in _voices) v.Output.Pause();
            _clock.Stop();
        }

        public void Seek(TimeSpan position)
        {
            if (!IsLoaded) return;
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            if (position > Duration) position = Duration;
            foreach (var v in _voices) v.Reader.CurrentTime = position;
            _offset = position;
            if (_clock.IsRunning) _clock.Restart(); else _clock.Reset();
        }

        public void SetGain(float gain)
        {
            _gain = gain;
            foreach (var v in _voices) v.Volume.Volume = gain;
        }

        public void Stop(int fadeMs = 0)
        {
            var old = _voices;
            _voices = new List<Voice>();
            var audible = _clock.IsRunning;
            _clock.Reset();
            _offset = TimeSpan.Zero;
            Path = null;

            if (old.Count == 0) return;
            if (fadeMs > 0 && audible)
            {
                foreach (var v in old) v.Fade.BeginFadeOut(fadeMs);
                Task.Delay(fadeMs + 150).ContinueWith(_ => old.ForEach(v => v.Dispose()));
            }
            else old.ForEach(v => v.Dispose());
        }

        public void Dispose() => Stop();
    }
}
