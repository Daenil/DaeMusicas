using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DaeMusicas
{
    /// <summary>
    /// SIMP: fila de pedidos do chat. A primeira posição é a música que está tocando;
    /// quando termina ou é pulada, ela sai da fila. Usar só na thread da UI.
    /// </summary>
    public partial class Player
    {
        private string _loadingId;
        private bool _playWhenLoaded;
        private int _failures;
        private readonly System.Collections.Generic.Dictionary<string, Task> _measures = new();

        public bool Loading => _loadingId != null;
        /// <summary>A fila do SIMP mudou (entrou, saiu ou trocou de ordem).</summary>
        public event Action QueueChanged;

        public byte[] SoundData { get; private set; }
        public int SoundToken { get; private set; }

        private SimpData Simp => Library.Simp;
        private List<string> Queue => Library.SimpQueue.TrackIds;
        public IEnumerable<Track> QueueTracks => Library.TracksOf(Library.SimpQueue);

        private void CancelLoading() => _loadingId = null;

        // ---------- Fila ----------

        /// <summary>Põe um vídeo no fim da fila; se o SIMP estiver ativo e parado, já começa a tocar.</summary>
        public int Enqueue(VideoInfo video, string requester)
        {
            var track = NewTrack(video.Id, video.Title, requester, (int)video.Duration.TotalSeconds);
            Queue.Add(track.Id);
            if (Simp.RadioList.FirstOrDefault(s => s.VideoId == video.Id) is { } repeated) repeated.Requester = requester;
            else
            {
                Simp.RadioList.Add(new SimpSong { VideoId = video.Id, Title = video.Title, Seconds = track.Seconds, Requester = requester });
                if (Simp.RadioList.Count > 300) Simp.RadioList.RemoveAt(0);
            }
            var position = Queue.Count;
            if (Simp.AddSound) _ = PlaySound(empty: false);
            if (Library.IsSimpActive && CurrentTrackId == null) Play(Queue[0]);
            QueueUpdated();
            return position;
        }

        private Track NewTrack(string videoId, string title, string requester, int seconds, bool radio = false)
        {
            var track = new Track { VideoId = videoId, Title = title, Requester = requester, Radio = radio, Seconds = seconds, CoverSearched = true };
            // Vídeo que já foi analisado não precisa ser medido de novo.
            if (Library.Tracks.FirstOrDefault(t => t.VideoId == videoId && t.Lufs != null && t.Peak > 0) is { } known)
                (track.Lufs, track.Peak) = (known.Lufs, known.Peak);
            Library.Tracks.Add(track);
            _ = FetchThumbnail(track);
            return track;
        }

        private static readonly HttpClient Images = new() { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

        private async Task FetchThumbnail(Track track)
        {
            try
            {
                var image = await Images.GetByteArrayAsync($"https://i.ytimg.com/vi/{track.VideoId}/mqdefault.jpg");
                if (Library.Find(track.Id) == null || !Covers.Save(track.Id, image)) return;
                track.CoverVersion = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % int.MaxValue);
                QueueUpdated();
            }
            catch (Exception ex) { App.Log($"Miniatura de {track.Title}: {ex.Message}"); }
        }

        private void QueueUpdated()
        {
            PlanRadio();
            Library.Prune();
            Prefetch();
            QueueChanged?.Invoke();
            Changed?.Invoke();
        }

        /// <summary>Tira a música atual da fila (vai para o histórico).</summary>
        private void Retire()
        {
            if (CurrentTrackId != null && Queue.Remove(CurrentTrackId))
            {
                Simp.Played.Add(CurrentTrackId);
                while (Simp.Played.Count > 30) Simp.Played.RemoveAt(0);
            }
            CurrentTrackId = null;
        }

        private void AdvanceSimp()
        {
            CancelLoading();
            // Parado com músicas na fila: "próxima" começa a primeira, sem descartar nada.
            var had = CurrentTrackId != null;
            Retire();
            if (Queue.Count > 0) Play(Queue[0]);
            else if (!StartRadio()) Finish(warn: had);
            QueueUpdated();
        }

        private void Finish(bool warn)
        {
            _engine.Stop(Settings.FadeMs);
            SeekToken++;
            if (warn && Simp.EmptySound) _ = PlaySound(empty: true);
        }

        private void StartSimp()
        {
            if (Queue.Count > 0) Play(Queue[0]);
            else StartRadio();
            QueueUpdated();
        }

        // Escolhe de antemão a próxima do rádio, quando não há pedido esperando.
        private void PlanRadio()
        {
            if (!Library.IsSimpActive || !Simp.Radio || Simp.RadioList.Count == 0 || Queue.Count > 1) { Simp.NextRadio = null; return; }

            var playing = CurrentTrack?.VideoId;
            // Músicas de quem está banido ficam fora do rádio, sem serem apagadas da lista.
            bool Blocked(string name) => name != null && Simp.BannedUsers.Contains(name, StringComparer.OrdinalIgnoreCase);

            if (Library.Find(Simp.NextRadio) is { } planned && Simp.RadioList.Any(s => s.VideoId == planned.VideoId) && !Blocked(planned.Requester) &&
                (planned.VideoId != playing || Simp.RadioList.Count == 1)) return;

            SimpSong song = null;
            for (var tried = 0; tried < Simp.RadioList.Count; tried++)
            {
                if (Simp.RadioIndex >= Simp.RadioList.Count) Simp.RadioIndex = 0;
                var candidate = Simp.RadioList[Simp.RadioIndex++];
                if (Blocked(candidate.Requester)) continue;
                song = candidate;
                if (song.VideoId != playing) break;
            }
            if (song == null) { Simp.NextRadio = null; return; }
            Simp.NextRadio = NewTrack(song.VideoId, song.Title, song.Requester, song.Seconds, radio: true).Id;
        }

        private bool StartRadio()
        {
            if (!Library.IsSimpActive || Queue.Count > 0) return false;
            PlanRadio();
            var id = Simp.NextRadio;
            if (Library.Find(id) == null) return false;
            Simp.NextRadio = null;
            Queue.Add(id);
            return Play(id);
        }

        private Track NextSimp() =>
            QueueTracks.FirstOrDefault(t => t.Id != CurrentTrackId) ?? Library.Find(Simp.NextRadio);

        /// <summary>Liga ou desliga o rádio.</summary>
        public void SetRadio(bool on)
        {
            Simp.Radio = on;
            // Fora do SIMP só guarda a escolha, avisando a tela e o Stream Deck.
            if (!Library.IsSimpActive) { QueueChanged?.Invoke(); Changed?.Invoke(); return; }
            if (on && CurrentTrackId == null && Queue.Count == 0) StartRadio();
            else if (!on && CurrentTrack?.Radio == true) { AdvanceSimp(); return; }
            QueueUpdated();
        }

        private void PreviousSimp()
        {
            if (!Simp.Played.Any(id => Library.Find(id) != null)) { if (_engine.IsLoaded) Seek(TimeSpan.Zero); return; }
            while (Simp.Played.Count > 0)
            {
                var id = Simp.Played[^1];
                Simp.Played.RemoveAt(Simp.Played.Count - 1);
                if (Library.Find(id) == null) continue;
                if (CurrentTrack?.Radio == true) Queue.Remove(CurrentTrackId);
                Queue.Remove(id);
                Queue.Insert(0, id);
                Play(id);
                QueueUpdated();
                return;
            }
        }

        private void RandomSimp()
        {
            var waiting = Queue.Where(id => id != CurrentTrackId).ToList();
            if (waiting.Count == 0) return;
            PlayNow(waiting[_random.Next(waiting.Count)]);
        }

        /// <summary>Passa uma música da fila na frente e toca.</summary>
        public void PlayNow(string trackId)
        {
            if (!Queue.Contains(trackId)) return;
            if (!Library.IsSimpActive) SwitchPlaylist(Library.SimpId);
            Play(trackId);
            QueueUpdated();
        }

        /// <summary>Embaralha o que está esperando (a música atual fica onde está).</summary>
        public bool ShuffleQueue()
        {
            var first = CurrentTrackId != null && Queue.FirstOrDefault() == CurrentTrackId ? 1 : 0;
            if (Queue.Count - first < 2) return false;
            var before = Queue.Skip(first).ToList();
            var after = before.OrderBy(_ => _random.Next()).ToList();
            if (after.SequenceEqual(before)) after.Reverse();
            Queue.RemoveRange(first, before.Count);
            Queue.AddRange(after);
            QueueUpdated();
            return true;
        }

        private void RemoveFromSimp(HashSet<string> ids)
        {
            var current = CurrentTrackId != null && ids.Contains(CurrentTrackId);
            if (current)
            {
                CancelLoading();
                _engine.Stop(Settings.FadeMs);
                CurrentTrackId = null;
                SeekToken++;
            }
            Queue.RemoveAll(ids.Contains);
            if (current && Library.IsSimpActive)
            {
                if (Queue.Count > 0) Play(Queue[0]);
                else StartRadio();
            }
            QueueUpdated();
        }

        public void ClearQueue() => RemoveFromSimp(Queue.ToHashSet());

        /// <summary>Bane a música: sai da fila, do rádio e não entra mais.</summary>
        public void BanSong(Track track)
        {
            if (track?.VideoId == null) return;
            if (!Simp.BannedSongs.Any(s => s.VideoId == track.VideoId))
                Simp.BannedSongs.Add(new SimpSong { VideoId = track.VideoId, Title = track.Title });
            Simp.RadioList.RemoveAll(s => s.VideoId == track.VideoId);
            RemoveFromSimp(QueueTracks.Where(t => t.VideoId == track.VideoId).Select(t => t.Id).ToHashSet());
        }

        public void BanUser(string name)
        {
            if (!Simp.BannedUsers.Contains(name, StringComparer.OrdinalIgnoreCase)) Simp.BannedUsers.Add(name);
            RemoveFromSimp(QueueTracks.Where(t => !t.Radio && string.Equals(t.Requester, name, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Id).ToHashSet());
        }

        // ---------- Áudio ----------

        private bool PlaySimp(Track track)
        {
            if (track.VideoId == null || !Queue.Contains(track.Id)) return false;
            // Quem toca é sempre a primeira da fila.
            if (Queue[0] != track.Id)
            {
                // Uma música do rádio interrompida não volta para a fila.
                var interrupted = Library.Find(Queue[0]);
                if (CurrentTrackId == Queue[0]) Retire();
                else if (interrupted?.Radio == true) Queue.RemoveAt(0);
                Queue.Remove(track.Id);
                Queue.Insert(0, track.Id);
                QueueChanged?.Invoke();
            }
            _engine.Stop(Settings.FadeMs);
            CurrentTrackId = track.Id;
            _loadingId = track.Id;
            _playWhenLoaded = true;
            SeekToken++;
            Changed?.Invoke();
            _ = Load(track);
            return true;
        }

        private async Task Load(Track track)
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var audio = await YouTube.Audio(track.VideoId);
                var download = clock.Elapsed.TotalSeconds;
                // Áudio que não rende som nenhum vira erro, em vez de a música sumir sem explicação.
                using (var probe = AudioEngine.FromMemory(audio)())
                    if (probe.Read(new byte[probe.WaveFormat.BlockAlign * 1024], 0, probe.WaveFormat.BlockAlign * 1024) == 0)
                        throw new System.IO.InvalidDataException("áudio sem amostras");
                // Com o equalizador ligado, mede antes de tocar; desligado, mede sem atrasar o início.
                var measuring = Measure(track, audio);
                if (Settings.Equalizer) await measuring;
                if (_loadingId != track.Id) return; // pularam enquanto carregava
                _loadingId = null;
                _engine.Load(AudioEngine.FromMemory(audio), Settings.Outputs, _appliedGain = GainFor(track), Settings.FadeMs, _playWhenLoaded);
                _failures = 0;
                if (clock.Elapsed.TotalSeconds > 1.5)
                    App.Log($"Demora para tocar {track.Title}: áudio {download:0.0}s, total {clock.Elapsed.TotalSeconds:0.0}s");
                SeekToken++;
                Prefetch();
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                App.Log($"Não foi possível tocar {track.VideoId} ({track.Title}): {ex.Message}");
                if (CurrentTrackId != track.Id) return;
                CancelLoading();
                Failed?.Invoke($"Pulei “{track.Title}”: {YouTube.Describe(ex)}.");
                Queue.Remove(track.Id);
                CurrentTrackId = null;
                // Evita ficar pulando sem parar quando a internet ou o YouTube falham.
                if (++_failures < 3)
                {
                    if (Queue.Count > 0) Play(Queue[0]);
                    else StartRadio();
                }
                QueueUpdated();
            }
        }

        // Cada música é medida uma vez só, e a que vai tocar não espera as outras.
        private Task Measure(Track track, byte[] audio)
        {
            if (track.Lufs != null) return Task.CompletedTask;
            if (_measures.TryGetValue(track.Id, out var running) && !running.IsCompleted) return running;
            return _measures[track.Id] = Run();

            async Task Run()
            {
                try
                {
                    var (lufs, peak) = await Task.Run(() => Loudness.Measure(AudioEngine.FromMemory(audio), CancellationToken.None));
                    track.Lufs = lufs;
                    track.Peak = peak;
                    if (track.Id == CurrentTrackId && _engine.IsLoaded) RefreshGain();
                    QueueChanged?.Invoke();
                }
                catch (Exception ex) { App.Log($"Volume de {track.Title}: {ex.Message}"); }
            }
        }

        // Deixa a próxima da fila pronta e solta da memória o que não é mais usado.
        private void Prefetch()
        {
            var next = Library.IsSimpActive ? NextSimp() : null;
            YouTube.Keep(CurrentTrack?.VideoId, next?.VideoId, Library.Find(Simp.Played.LastOrDefault())?.VideoId);
            if (next != null) _ = Prepare(next);
        }

        private async Task Prepare(Track track)
        {
            try
            {
                var audio = await YouTube.Audio(track.VideoId);
                await Measure(track, audio);
            }
            catch (Exception ex) { App.Log($"Preparando {track.Title}: {ex.Message}"); }
        }

        private async Task PlaySound(bool empty)
        {
            try
            {
                var sound = await Sounds.Get(empty);
                if (sound == null) return;
                SoundData = sound;
                SoundToken++;
                if (!Settings.Muted)
                    AudioEngine.PlayEffect(SoundData, Settings.Outputs, (float)(Math.Pow(Settings.Volume / 100.0, 2) * 0.55));
                Changed?.Invoke();
            }
            catch (Exception ex) { App.Log($"Som de aviso: {ex.Message}"); }
        }
    }
}
