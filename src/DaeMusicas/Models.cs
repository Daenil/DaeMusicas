using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DaeMusicas
{
    public class Track
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Path { get; set; }
        public string Title { get; set; }
        /// <summary>Incrementa quando a capa muda, para invalidar o cache do overlay e do Stream Deck.</summary>
        public int CoverVersion { get; set; }
        public bool CoverSearched { get; set; }
        /// <summary>Volume médio medido; vazio enquanto não foi analisada.</summary>
        public double? Lufs { get; set; }
        public double Peak { get; set; }

        // SIMP: pedidos do chat tocados direto do YouTube (nenhum áudio é salvo em disco).
        public string VideoId { get; set; }
        public string Requester { get; set; }
        public bool Radio { get; set; }
        public int Seconds { get; set; }
    }

    public class SimpSong
    {
        public string VideoId { get; set; }
        public string Title { get; set; }
        public int Seconds { get; set; }
        /// <summary>Quem pediu, para o nome aparecer quando o rádio repetir.</summary>
        public string Requester { get; set; }
    }

    public class SimpData
    {
        public int MaxMinutes { get; set; } = 5;
        public int MaxPerUser { get; set; } = 5;
        public bool Radio { get; set; } = true;
        public bool AddSound { get; set; }
        public bool EmptySound { get; set; }
        /// <summary>Versão anterior: um interruptor para os dois sons.</summary>
        public bool? Sounds { get; set; }
        /// <summary>Próxima música do rádio, já escolhida para a capa aparecer na tecla de pular.</summary>
        public string NextRadio { get; set; }
        /// <summary>Pedidos antigos (só título e link) para o modo rádio.</summary>
        public List<SimpSong> RadioList { get; set; } = new();
        public int RadioIndex { get; set; }
        /// <summary>Faixas já tocadas, para o botão "anterior".</summary>
        public List<string> Played { get; set; } = new();
        public List<string> BannedUsers { get; set; } = new();
        public List<SimpSong> BannedSongs { get; set; } = new();
    }

    public class Playlist
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; }
        public List<string> TrackIds { get; set; } = new();
    }

    public class OverlayConfig
    {
        public string Position { get; set; } = "bottom-left";
        public string AccentColor { get; set; } = "#8B5CF6";
        public string BackgroundColor { get; set; } = "#121218";
        public int Opacity { get; set; } = 90;
        public int Seconds { get; set; } = 8;          // 0 = sempre visível
        public int Scale { get; set; } = 100;
        public string Label { get; set; } = "Tocando agora";
        public bool ShowCover { get; set; } = true;
        public bool ShowProgress { get; set; } = true;
    }

    public class Settings
    {
        public List<string> Outputs { get; set; } = new() { "default" };
        public bool OverlayAudio { get; set; }
        public int Volume { get; set; } = 60;
        public bool Muted { get; set; }
        public bool Shuffle { get; set; }
        public string Repeat { get; set; } = "all";    // all | one | off
        public int FadeMs { get; set; } = 500;
        public bool Equalizer { get; set; }
        public bool OnlineCovers { get; set; } = true;
        public bool StartMinimized { get; set; }
        public bool CloseToTray { get; set; } = true;
        public int Port { get; set; } = 47800;
        public OverlayConfig Overlay { get; set; } = new();
    }

    public class Library
    {
        public Settings Settings { get; set; } = new();
        public List<Track> Tracks { get; set; } = new();
        public List<Playlist> Playlists { get; set; } = new();
        public string CurrentPlaylistId { get; set; }
        public SimpData Simp { get; set; } = new();

        public const string SimpId = "simp";
        public bool IsSimpActive => CurrentPlaylistId == SimpId;
        public Playlist SimpQueue => FindPlaylist(SimpId);
        public IEnumerable<Playlist> LocalPlaylists => Playlists.Where(p => p.Id != SimpId);

        public static readonly string[] Extensions = { ".mp3", ".wav", ".flac", ".m4a", ".mp4", ".aac", ".ogg", ".aif", ".aiff" };

        public static string DataDir { get; } =
            Environment.GetEnvironmentVariable("DAEMUSICAS_DATA") is { Length: > 0 } custom
                ? custom
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DaeMusicas");

        public static string CoversDir => System.IO.Path.Combine(DataDir, "covers");
        private static string FilePath => System.IO.Path.Combine(DataDir, "library.json");

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        // O programa se chamava DaeDeck: na primeira abertura, traz a biblioteca, as capas e as análises.
        // A pasta antiga fica intacta, como cópia de segurança.
        private static void ImportOldData()
        {
            if (Environment.GetEnvironmentVariable("DAEMUSICAS_DATA") is { Length: > 0 } || File.Exists(FilePath)) return;
            var old = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DaeDeck");
            var oldLibrary = System.IO.Path.Combine(old, "library.json");
            if (!File.Exists(oldLibrary)) return;
            var oldCovers = System.IO.Path.Combine(old, "covers");
            if (Directory.Exists(oldCovers))
                foreach (var cover in Directory.EnumerateFiles(oldCovers))
                    File.Copy(cover, System.IO.Path.Combine(CoversDir, System.IO.Path.GetFileName(cover)), true);
            File.Copy(oldLibrary, FilePath); // por último: só vale se as capas vieram
        }

        public static Library Load()
        {
            Directory.CreateDirectory(CoversDir);
            ImportOldData();
            Library library = null;
            if (File.Exists(FilePath))
            {
                try { library = JsonSerializer.Deserialize<Library>(File.ReadAllText(FilePath), Json); }
                catch (JsonException)
                {
                    File.Copy(FilePath, FilePath + ".corrompido-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
                }
            }
            library ??= new Library();
            if (library.Simp.Sounds == true) library.Simp.AddSound = library.Simp.EmptySound = true;
            library.Simp.Sounds = null;
            // Recupera quem pediu nas listas do rádio criadas antes de o nome ser guardado.
            foreach (var song in library.Simp.RadioList.Where(s => s.Requester == null))
                song.Requester = library.Tracks.LastOrDefault(t => t.VideoId == song.VideoId && !t.Radio && !string.IsNullOrEmpty(t.Requester))?.Requester;
            foreach (var t in library.Tracks.Where(t => t.Radio && t.Requester?.StartsWith("📻") == true))
                t.Requester = library.Simp.RadioList.FirstOrDefault(s => s.VideoId == t.VideoId)?.Requester;
            // Análises de um áudio que veio vazio são refeitas.
            foreach (var t in library.Tracks.Where(t => t.VideoId != null && t.Peak <= 0)) t.Lufs = null;
            if (library.SimpQueue == null)
                library.Playlists.Insert(0, new Playlist { Id = SimpId, Name = "SIMP" });
            if (!library.LocalPlaylists.Any())
                library.Playlists.Add(new Playlist { Name = "Padrão" });
            if (library.Playlists.All(p => p.Id != library.CurrentPlaylistId))
                library.CurrentPlaylistId = library.LocalPlaylists.First().Id;
            return library;
        }

        public void Save()
        {
            Directory.CreateDirectory(DataDir);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, true);
        }

        public Track Find(string trackId) => Tracks.FirstOrDefault(t => t.Id == trackId);
        public Playlist FindPlaylist(string id) => Playlists.FirstOrDefault(p => p.Id == id);
        public Playlist Current => FindPlaylist(CurrentPlaylistId) ?? Playlists[0];

        public IEnumerable<Track> TracksOf(Playlist playlist)
        {
            var byId = Tracks.ToDictionary(t => t.Id);
            return playlist.TrackIds.Where(byId.ContainsKey).Select(id => byId[id]);
        }

        public static string CoverPath(string trackId) => System.IO.Path.Combine(CoversDir, trackId + ".png");

        /// <summary>Importa arquivos e pastas (com subpastas) para a playlist. Devolve as faixas adicionadas.</summary>
        public List<Track> Import(IEnumerable<string> paths, Playlist playlist)
        {
            var files = new List<string>();
            foreach (var path in paths)
            {
                if (Directory.Exists(path))
                    files.AddRange(Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                        .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase));
                else if (File.Exists(path))
                    files.Add(path);
            }

            var added = new List<Track>();
            var known = Tracks.Where(t => t.Path != null).ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
            var inPlaylist = new HashSet<string>(playlist.TrackIds);
            foreach (var file in files.Where(f => Extensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())))
            {
                if (!known.TryGetValue(file, out var track))
                {
                    track = new Track { Path = file, Title = System.IO.Path.GetFileNameWithoutExtension(file) };
                    Tracks.Add(track);
                    known[file] = track;
                }
                if (inPlaylist.Add(track.Id))
                {
                    playlist.TrackIds.Add(track.Id);
                    added.Add(track);
                }
            }
            return added;
        }

        /// <summary>Remove faixas que não estão em nenhuma playlist (os arquivos de música não são tocados).</summary>
        public void Prune()
        {
            var used = new HashSet<string>(Playlists.SelectMany(p => p.TrackIds).Concat(Simp.Played).Append(Simp.NextRadio));
            foreach (var orphan in Tracks.Where(t => !used.Contains(t.Id)).ToList())
            {
                Tracks.Remove(orphan);
                try { File.Delete(CoverPath(orphan.Id)); } catch (IOException) { }
            }
        }
    }
}
