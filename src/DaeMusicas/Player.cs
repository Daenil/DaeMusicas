using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Threading;

namespace DaeMusicas
{
    /// <summary>Fila e controles. Uma fila nunca mistura faixas de playlists diferentes. Usar só na thread da UI.</summary>
    public partial class Player : IDisposable
    {
        private readonly AudioEngine _engine = new();
        private readonly Random _random = new();
        private readonly List<string> _history = new();
        private readonly HashSet<string> _shuffled = new();
        private string _plannedNext; // próxima sorteada no modo aleatório, para a tecla do Stream Deck mostrar a capa certa
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private int _ticks;

        public Library Library { get; }
        public Settings Settings => Library.Settings;
        public string CurrentTrackId { get; private set; }
        public Track CurrentTrack => Library.Find(CurrentTrackId);
        public bool IsPlaying => _engine.IsPlaying;
        public TimeSpan Position => _engine.Position;
        public TimeSpan Duration => _engine.Duration;
        /// <summary>Muda a cada salto de posição, para o overlay se ressincronizar.</summary>
        public int SeekToken { get; private set; }
        public int PreviewToken { get; private set; }

        public event Action Changed;
        public event Action Progress;
        public event Action<string> Failed;

        public Player(Library library)
        {
            Library = library;
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        /// <summary>Correção do equalizador para uma faixa (1 = sem correção).</summary>
        public float TrackGain(Track track) => Settings.Equalizer ? Loudness.Gain(track) : 1f;

        private float GainFor(Track track) =>
            Settings.Muted ? 0f : (float)Math.Pow(Settings.Volume / 100.0, 2) * TrackGain(track);

        /// <summary>Reaplica o volume na música atual (equalizador ligado/desligado ou análise concluída).</summary>
        public void RefreshGain()
        {
            var gain = GainFor(CurrentTrack);
            // Mudança do equalizador no meio da música vai devagar e fica no registro.
            if (_engine.IsPlaying && _appliedGain > 0 && gain > 0 && Math.Abs(20 * Math.Log10(gain / _appliedGain)) > 0.5)
                App.Log($"Equalizador: {20 * Math.Log10(gain / _appliedGain):+0.0;-0.0} dB durante {CurrentTrack?.Title}");
            _appliedGain = gain;
            _engine.SetGain(gain, rampMs: 3000);
            Changed?.Invoke();
        }

        private float _appliedGain;

        private void Tick()
        {
            if (_engine.Ended)
            {
                if (Library.IsSimpActive) Next(automatic: true);
                else if (Settings.Repeat == "one") Play(CurrentTrackId);
                else Next(automatic: true);
                return;
            }
            if (_engine.IsPlaying && ++_ticks % 2 == 0) Progress?.Invoke();
        }

        public bool Play(string trackId, string playlistId = null, bool addToHistory = true)
        {
            var track = Library.Find(trackId);
            if (track == null) return false;

            if (playlistId != null && Library.FindPlaylist(playlistId)?.TrackIds.Contains(trackId) == true)
                SwitchPlaylist(playlistId);
            if (!Library.Current.TrackIds.Contains(trackId))
            {
                var owner = Library.Playlists.FirstOrDefault(p => p.TrackIds.Contains(trackId));
                if (owner == null) return false;
                SwitchPlaylist(owner.Id);
            }

            if (Library.IsSimpActive) return PlaySimp(track);

            CancelLoading();
            var previous = CurrentTrackId;
            try
            {
                _engine.Load(AudioEngine.FromFile(track.Path), Settings.Outputs, _appliedGain = GainFor(track), Settings.FadeMs, play: true);
            }
            catch (Exception ex)
            {
                App.Log($"Não foi possível tocar {track.Path}: {ex.Message}");
                Failed?.Invoke($"Não foi possível tocar “{track.Title}”: {ex.Message}");
                return false;
            }

            CurrentTrackId = trackId;
            _shuffled.Add(trackId);
            if (addToHistory && previous != null && previous != trackId) _history.Add(previous);
            SeekToken++;
            Changed?.Invoke();
            return true;
        }

        private void SwitchPlaylist(string playlistId)
        {
            if (Library.CurrentPlaylistId == playlistId) return;
            CancelLoading();
            Library.CurrentPlaylistId = playlistId;
            _history.Clear();
            _shuffled.Clear();
            Library.Save();
        }

        /// <summary>Troca de playlist; se algo estava tocando, começa a tocar a nova.</summary>
        public void SelectPlaylist(string playlistId, bool? startPlaying = null)
        {
            if (Library.FindPlaylist(playlistId) == null) return;
            var play = startPlaying ?? IsPlaying;
            if (Library.CurrentPlaylistId != playlistId)
            {
                SwitchPlaylist(playlistId);
                _engine.Stop(Settings.FadeMs);
                CurrentTrackId = null;
                SeekToken++;
            }
            if (play && !IsPlaying) PlayFirst();
            Changed?.Invoke();
        }

        private void PlayFirst()
        {
            var ids = Library.Current.TrackIds;
            if (Library.IsSimpActive) { StartSimp(); return; }
            if (ids.Count == 0) return;
            if (Settings.Shuffle) Random();
            else PlayFrom(0, 1);
        }

        // Tenta a partir do índice, pulando arquivos que sumiram ou estão com defeito.
        private void PlayFrom(int index, int step)
        {
            var ids = Library.Current.TrackIds.ToList();
            for (var tried = 0; tried < ids.Count; tried++)
            {
                var i = ((index + tried * step) % ids.Count + ids.Count) % ids.Count;
                if (Play(ids[i])) return;
            }
            Stop();
        }

        public void Toggle()
        {
            if (Loading) { _playWhenLoaded = !_playWhenLoaded; Changed?.Invoke(); return; }
            if (_engine.IsPlaying) _engine.Pause();
            else if (_engine.IsLoaded) _engine.Play();
            else if (CurrentTrackId != null) { Play(CurrentTrackId); return; }
            else { PlayFirst(); return; }
            SeekToken++;
            Changed?.Invoke();
        }

        public void Stop()
        {
            CancelLoading();
            _engine.Stop(Settings.FadeMs);
            Changed?.Invoke();
        }

        public void Next(bool automatic = false)
        {
            if (Library.IsSimpActive) { AdvanceSimp(); return; }

            var ids = Library.Current.TrackIds;
            if (ids.Count == 0) { Stop(); return; }

            if (Settings.Shuffle)
            {
                var left = ids.Where(id => !_shuffled.Contains(id)).ToList();
                if (left.Count == 0)
                {
                    if (automatic && Settings.Repeat == "off") { Stop(); return; }
                    _shuffled.Clear();
                    left = ids.Where(id => id != CurrentTrackId).ToList();
                    if (left.Count == 0) left = ids.ToList();
                }
                var planned = _plannedNext != null && left.Contains(_plannedNext) && _plannedNext != CurrentTrackId;
                var pick = planned ? _plannedNext : left[_random.Next(left.Count)];
                _plannedNext = null;
                if (!Play(pick)) { _shuffled.Add(pick); PlayFrom(ids.IndexOf(pick) + 1, 1); }
                return;
            }

            var index = ids.IndexOf(CurrentTrackId);
            if (automatic && Settings.Repeat == "off" && index == ids.Count - 1) { Stop(); return; }
            PlayFrom(index + 1, 1);
        }

        /// <summary>Faixa que o botão "próxima" vai tocar (no aleatório, a sorteada de antemão).</summary>
        public Track PeekNext()
        {
            if (Library.IsSimpActive) return NextSimp();

            var ids = Library.Current.TrackIds;
            if (ids.Count == 0) return null;
            if (Settings.Shuffle)
            {
                var left = ids.Where(id => !_shuffled.Contains(id)).ToList();
                if (left.Count == 0) left = ids.Where(id => id != CurrentTrackId).ToList();
                if (left.Count == 0) return CurrentTrack;
                if (_plannedNext == null || !left.Contains(_plannedNext)) _plannedNext = left[_random.Next(left.Count)];
                return Library.Find(_plannedNext);
            }
            var index = ids.IndexOf(CurrentTrackId);
            return Library.Find(ids[(index + 1) % ids.Count]);
        }

        /// <summary>Faixa que o botão "anterior" vai tocar (ignora o recomeço da música atual).</summary>
        public Track PeekPrevious()
        {
            if (Library.IsSimpActive) return Library.Find(Library.Simp.Played.LastOrDefault());

            var ids = Library.Current.TrackIds;
            for (var i = _history.Count - 1; i >= 0; i--)
                if (ids.Contains(_history[i])) return Library.Find(_history[i]);
            if (ids.Count == 0) return null;
            return Library.Find(ids[((Math.Max(ids.IndexOf(CurrentTrackId), 0) - 1) % ids.Count + ids.Count) % ids.Count]);
        }

        public void Previous()
        {
            // Volta sempre para a anterior (a capa na tecla do Stream Deck é a dela).
            if (Library.IsSimpActive) { PreviousSimp(); return; }
            while (_history.Count > 0)
            {
                var id = _history[^1];
                _history.RemoveAt(_history.Count - 1);
                if (Library.Current.TrackIds.Contains(id) && Play(id, addToHistory: false)) return;
            }
            var ids = Library.Current.TrackIds;
            if (ids.Count > 0) PlayFrom(Math.Max(ids.IndexOf(CurrentTrackId), 0) - 1, -1);
        }

        public void Random()
        {
            if (Library.IsSimpActive) { RandomSimp(); return; }

            var ids = Library.Current.TrackIds.Where(id => id != CurrentTrackId).ToList();
            if (ids.Count == 0) ids = Library.Current.TrackIds.ToList();
            while (ids.Count > 0)
            {
                var i = _random.Next(ids.Count);
                if (Play(ids[i])) return;
                ids.RemoveAt(i);
            }
        }

        public void Seek(TimeSpan position)
        {
            _engine.Seek(position);
            SeekToken++;
            Changed?.Invoke();
        }

        public void SetVolume(int volume)
        {
            Settings.Volume = Math.Clamp(volume, 0, 100);
            Settings.Muted = false;
            _engine.SetGain(_appliedGain = GainFor(CurrentTrack));
            Changed?.Invoke();
        }

        public void ToggleMute()
        {
            Settings.Muted = !Settings.Muted;
            _engine.SetGain(GainFor(CurrentTrack));
            Changed?.Invoke();
        }

        public void ToggleShuffle()
        {
            Settings.Shuffle = !Settings.Shuffle;
            _shuffled.Clear();
            _plannedNext = null;
            Changed?.Invoke();
        }

        public void CycleRepeat()
        {
            Settings.Repeat = Settings.Repeat == "all" ? "one" : Settings.Repeat == "one" ? "off" : "all";
            Changed?.Invoke();
        }

        /// <summary>Reabre as saídas de áudio sem perder a posição.</summary>
        public void ApplyOutputs()
        {
            if (_engine.IsLoaded)
            {
                var source = _engine.Source;
                var position = Position;
                var playing = IsPlaying;
                _engine.Stop();
                try { _engine.Load(source, Settings.Outputs, GainFor(CurrentTrack), 0, playing, position); }
                catch (Exception ex) { Failed?.Invoke(ex.Message); }
                SeekToken++;
            }
            Changed?.Invoke();
        }

        public void NotifyChanged() => Changed?.Invoke();

        public void PreviewOverlay()
        {
            PreviewToken++;
            Changed?.Invoke();
        }

        /// <summary>Remove faixa da playlist; se ela estiver tocando, para.</summary>
        public void Remove(Playlist playlist, IEnumerable<string> trackIds)
        {
            var ids = trackIds.ToHashSet();
            if (playlist.Id == Library.SimpId) { RemoveFromSimp(ids); return; }
            playlist.TrackIds.RemoveAll(ids.Contains);
            if (playlist.Id == Library.CurrentPlaylistId && CurrentTrackId != null && ids.Contains(CurrentTrackId))
            {
                _engine.Stop(Settings.FadeMs);
                CurrentTrackId = null;
            }
            Library.Prune();
            Library.Save();
            Changed?.Invoke();
        }

        private static string Normalize(string text)
        {
            var result = new StringBuilder();
            foreach (var c in (text ?? "").Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                result.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
            }
            return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Busca na playlist atual, por número da lista ou por pedaços do nome (sem acento/maiúscula).</summary>
        public Track Search(string query)
        {
            var tracks = Library.TracksOf(Library.Current).ToList();
            var text = Normalize(query);
            if (text.Length == 0) return null;
            if (int.TryParse(query.Trim().TrimStart('#'), out var number) && number >= 1 && number <= tracks.Count)
                return tracks[number - 1];

            var words = text.Split(' ');
            return tracks.FirstOrDefault(t => Normalize(t.Title) == text)
                ?? tracks.Where(t => Normalize(t.Title).Contains(text)).OrderBy(t => t.Title.Length).FirstOrDefault()
                ?? tracks.Where(t => words.All(Normalize(t.Title).Contains)).OrderBy(t => t.Title.Length).FirstOrDefault();
        }

        public void Dispose()
        {
            _timer.Stop();
            _engine.Dispose();
        }
    }
}
