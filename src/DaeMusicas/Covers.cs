using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DaeMusicas
{
    public record CoverCandidate(string Source, string Description, byte[] Image);

    /// <summary>Capas: a embutida no arquivo; senão iTunes, Deezer e por fim o primeiro vídeo do YouTube.</summary>
    public static class Covers
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en;q=0.8");
            return client;
        }

        public static async Task<bool> FindAndSave(Track track, bool online)
        {
            var embedded = TagReader.ReadCover(track.Path);
            if (embedded != null && Save(track.Id, embedded)) return true;
            if (!online) return false;

            var query = CleanQuery(track.Title);
            foreach (var source in new Func<Task<List<CoverCandidate>>>[]
                     { () => ITunes(query, 3, strict: true), () => Deezer(query, 3, strict: true), () => YouTube(query, 1) })
            {
                var found = await source();
                if (found.Count > 0 && Save(track.Id, found[0].Image)) return true;
            }
            return false;
        }

        public static async Task<List<CoverCandidate>> Candidates(string query)
        {
            var all = await Task.WhenAll(YouTube(query, 6), ITunes(query, 4, strict: false), Deezer(query, 4, strict: false));
            return all.SelectMany(x => x).ToList();
        }

        public static string CleanQuery(string title)
        {
            var text = Regex.Replace(title ?? "", @"[\[\(](official|video|audio|lyrics?|hd|hq|4k)[^\]\)]*[\]\)]", " ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"^\s*\d{1,3}\s*[\.\-_]\s+", "");
            return Regex.Replace(text.Replace('_', ' '), @"\s+", " ").Trim();
        }

        // Para o iTunes e o Deezer, só aceita resultado cujo título apareça no nome do arquivo.
        private static bool Matches(string query, string title)
        {
            static string[] Words(string s) => Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 1).ToArray();
            var inQuery = Words(query).ToHashSet();
            var words = Words(Regex.Replace(title, @"[\(\[].*?[\)\]]", " "));
            return words.Length > 0 && words.All(inQuery.Contains);
        }

        private static Task<List<CoverCandidate>> ITunes(string query, int limit, bool strict) => Safe(async () =>
        {
            var json = await Http.GetStringAsync($"https://itunes.apple.com/search?media=music&entity=song&limit={limit}&term={Uri.EscapeDataString(query)}");
            using var doc = JsonDocument.Parse(json);
            var list = new List<CoverCandidate>();
            foreach (var item in doc.RootElement.GetProperty("results").EnumerateArray())
            {
                var title = item.GetProperty("trackName").GetString();
                if (strict && !Matches(query, title)) continue;
                var url = item.GetProperty("artworkUrl100").GetString().Replace("100x100bb", "600x600bb");
                list.Add(new CoverCandidate("iTunes", $"{item.GetProperty("artistName").GetString()} – {title}", await Http.GetByteArrayAsync(url)));
                if (strict) break;
            }
            return list;
        });

        private static Task<List<CoverCandidate>> Deezer(string query, int limit, bool strict) => Safe(async () =>
        {
            var json = await Http.GetStringAsync($"https://api.deezer.com/search?limit={limit}&q={Uri.EscapeDataString(query)}");
            using var doc = JsonDocument.Parse(json);
            var list = new List<CoverCandidate>();
            foreach (var item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                var title = item.GetProperty("title").GetString();
                if (strict && !Matches(query, title)) continue;
                var url = item.GetProperty("album").GetProperty("cover_big").GetString();
                list.Add(new CoverCandidate("Deezer", $"{item.GetProperty("artist").GetProperty("name").GetString()} – {title}", await Http.GetByteArrayAsync(url)));
                if (strict) break;
            }
            return list;
        });

        private static Task<List<CoverCandidate>> YouTube(string query, int limit) => Safe(async () =>
        {
            var html = await Http.GetStringAsync($"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}");
            var ids = Regex.Matches(html, "\"videoRenderer\":\\{\"videoId\":\"([\\w-]{11})\"")
                .Select(m => m.Groups[1].Value).Distinct().Take(limit).ToList();
            var list = new List<CoverCandidate>();
            foreach (var id in ids)
            {
                var response = await Http.GetAsync($"https://i.ytimg.com/vi/{id}/maxresdefault.jpg");
                if (!response.IsSuccessStatusCode) response = await Http.GetAsync($"https://i.ytimg.com/vi/{id}/mqdefault.jpg");
                if (response.IsSuccessStatusCode)
                    list.Add(new CoverCandidate("YouTube", "Miniatura de vídeo", await response.Content.ReadAsByteArrayAsync()));
            }
            return list;
        });

        private static async Task<List<CoverCandidate>> Safe(Func<Task<List<CoverCandidate>>> search)
        {
            try { return await search(); }
            catch (Exception ex)
            {
                App.Log("Busca de capa falhou: " + ex.Message);
                return new List<CoverCandidate>();
            }
        }

        public static BitmapSource Decode(byte[] bytes, int width = 0)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (width > 0) image.DecodePixelWidth = width;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }

        /// <summary>Recorta o centro em um quadrado e grava como PNG de 288 px.</summary>
        public static bool Save(string trackId, byte[] bytes)
        {
            try
            {
                var source = Decode(bytes);
                var side = Math.Min(source.PixelWidth, source.PixelHeight);
                var square = new CroppedBitmap(source, new Int32Rect((source.PixelWidth - side) / 2, (source.PixelHeight - side) / 2, side, side));
                var visual = new DrawingVisual();
                RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
                using (var context = visual.RenderOpen()) context.DrawImage(square, new Rect(0, 0, 288, 288));
                var target = new RenderTargetBitmap(288, 288, 96, 96, PixelFormats.Pbgra32);
                target.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                using var file = File.Create(Library.CoverPath(trackId));
                encoder.Save(file);
                return true;
            }
            catch (Exception ex)
            {
                App.Log("Imagem de capa inválida: " + ex.Message);
                return false;
            }
        }
    }
}
