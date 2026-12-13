using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace DaeMusicas
{
    public record VideoInfo(string Id, string Title, TimeSpan Duration)
    {
        public string Author { get; init; }
    }

    /// <summary>
    /// Busca no YouTube e traz o áudio direto para a memória. Nada é gravado em disco:
    /// o que não é a música atual, a anterior ou a próxima é descartado.
    /// </summary>
    public static class YouTube
    {
        private static readonly YoutubeClient Client = NewClient();

        private static YoutubeClient NewClient() => new(new HttpClient(new OnlyAudio
        {
            InnerHandler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                // Mantém a conexão aberta entre um pedido e outro.
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10)
            }
        }));

        // Vídeos que a busca já descreveu, para não perguntar de novo quando um deles é escolhido.
        private static readonly ConcurrentDictionary<string, VideoInfo> Known = new();

        /// <summary>
        /// Para montar a lista de formatos a biblioteca testa um por um, vídeos inclusive, e desiste se o YouTube
        /// recusar qualquer deles. Só o áudio interessa: os outros testes são respondidos aqui mesmo, sem rede.
        /// </summary>
        private class OnlyAudio : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var url = request.RequestUri;
                if (url.AbsolutePath != "/videoplayback") return await base.SendAsync(request, cancel);
                if (!Uri.UnescapeDataString(url.Query).Contains("mime=audio/mp4"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
                var response = await base.SendAsync(request, cancel);
                // Um formato recusado fica de fora, sem derrubar os outros.
                if (response.StatusCode == HttpStatusCode.Forbidden) response.StatusCode = HttpStatusCode.NotFound;
                return response;
            }
        }

        private static VideoInfo Remember(VideoInfo video)
        {
            if (Known.Count > 500) Known.Clear();
            return Known[video.Id] = video;
        }
        private static readonly Dictionary<string, Task<byte[]>> Cache = new(); // usar só na thread da UI

        private static readonly Regex Link = new(
            @"(?:youtu\.be/|youtube\.com/(?:watch\?(?:\S*&)?v=|shorts/|live/|embed/))([A-Za-z0-9_-]{11})", RegexOptions.IgnoreCase);

        public static string LinkId(string text) => Link.Match(text ?? "") is { Success: true } m ? m.Groups[1].Value : null;

        public static Task<VideoInfo> Get(string videoId, CancellationToken cancel) => Task.Run(async () =>
        {
            if (Known.TryGetValue(videoId, out var known)) return known;
            var video = await Client.Videos.GetAsync(VideoId.Parse(videoId), cancel);
            return Remember(new VideoInfo(video.Id.Value, video.Title, video.Duration ?? TimeSpan.Zero) { Author = video.Author.ChannelTitle });
        }, cancel);

        /// <summary>Primeiro resultado da busca que passa no filtro (duração, banidas...).</summary>
        public static Task<VideoInfo> Search(string query, Func<VideoInfo, bool> accept, CancellationToken cancel) => Task.Run(async () =>
        {
            var seen = 0;
            await foreach (var video in Client.Search.GetVideosAsync(query, cancel))
            {
                var info = new VideoInfo(video.Id.Value, video.Title, video.Duration ?? TimeSpan.Zero) { Author = video.Author.ChannelTitle };
                if (accept(info)) return Remember(info);
                if (++seen >= 15) break;
            }
            return null;
        }, cancel);

        /// <summary>Primeiros resultados de uma busca, para as sugestões na tela.</summary>
        public static Task<List<VideoInfo>> Suggest(string query, int count, CancellationToken cancel) => Task.Run(async () =>
        {
            var found = new List<VideoInfo>();
            await foreach (var video in Client.Search.GetVideosAsync(query, cancel))
            {
                found.Add(Remember(new VideoInfo(video.Id.Value, video.Title, video.Duration ?? TimeSpan.Zero) { Author = video.Author.ChannelTitle }));
                if (found.Count >= count) break;
            }
            return found;
        }, cancel);

        /// <summary>Motivo de uma falha, em palavras que o chat entende.</summary>
        public static string Describe(Exception ex) => ex switch
        {
            VideoUnavailableException => "o vídeo está indisponível (privado, removido ou bloqueado)",
            VideoUnplayableException => "o YouTube não deixa tocar esse vídeo (restrição de idade, de região ou é pago)",
            RequestLimitExceededException => "o YouTube limitou os pedidos; tente de novo em alguns minutos",
            HttpRequestException => "não consegui conectar ao YouTube",
            OperationCanceledException => "o YouTube demorou demais para responder",
            InvalidOperationException => "o vídeo não tem um áudio que o programa consiga tocar",
            InvalidDataException => "o Windows não conseguiu ler o áudio desse vídeo",
            _ => "o YouTube não liberou o áudio desse vídeo, mesmo tentando várias vezes (costuma ser vídeo marcado como infantil, restrição de idade ou de região, ou vídeo pago)"
        };

        private static readonly ConcurrentDictionary<string, (IStreamInfo Stream, DateTime At)> Streams = new();
        private const int Attempts = 5;

        // Vídeo que não existe ou pedido cancelado não melhoram tentando de novo.
        private static bool Passing(Exception ex, CancellationToken cancel) =>
            !cancel.IsCancellationRequested && ex is not VideoUnavailableException;

        private static async Task<IStreamInfo> AudioStream(string videoId, CancellationToken cancel)
        {
            // O endereço achado ao aceitar o pedido é reaproveitado na hora de tocar.
            if (Streams.TryGetValue(videoId, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(20)) return known.Stream;
            IStreamInfo stream = null;
            // O YouTube às vezes recusa o endereço que ele mesmo acabou de entregar; uma nova consulta traz outro.
            for (var attempt = 1; stream == null; attempt++)
            {
                try
                {
                    // Nas últimas tentativas, com uma sessão nova.
                    var client = attempt < 4 ? Client : NewClient();
                    var manifest = await client.Videos.Streams.GetManifestAsync(VideoId.Parse(videoId), cancel);
                    // Só AAC (mp4), que o Windows sabe decodificar.
                    stream = manifest.GetAudioOnlyStreams().Where(s => s.Container == Container.Mp4)
                                     .OrderByDescending(s => s.Bitrate.BitsPerSecond).FirstOrDefault()
                             ?? throw new InvalidOperationException("vídeo sem áudio compatível");
                }
                catch (Exception ex) when (attempt < Attempts && Passing(ex, cancel))
                {
                    App.Log($"Tentativa {attempt} para {videoId}: {ex.Message.Split('\n')[0]}");
                    await Task.Delay(250 * attempt, cancel);
                }
            }
            Streams[videoId] = (stream, DateTime.UtcNow);
            return stream;
        }

        /// <summary>Confere se o áudio do vídeo pode mesmo ser aberto (antes de aceitar o pedido).</summary>
        public static Task Check(string videoId, CancellationToken cancel) => Task.Run(() => AudioStream(videoId, cancel), cancel);

        /// <summary>Áudio do vídeo na memória.</summary>
        public static Task<byte[]> Audio(string videoId)
        {
            if (Cache.TryGetValue(videoId, out var cached) && !cached.IsFaulted && !cached.IsCanceled) return cached;
            return Cache[videoId] = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var stream = await AudioStream(videoId, timeout.Token);
                        var memory = new MemoryStream();
                        await Client.Videos.Streams.CopyToAsync(stream, memory, null, timeout.Token);
                        return ForWindows(memory.ToArray());
                    }
                    catch (Exception ex)
                    {
                        Streams.TryRemove(videoId, out _); // endereço recusado não serve mais
                        if (attempt >= 3 || !Passing(ex, timeout.Token)) throw;
                        App.Log($"Download {attempt} de {videoId}: {ex.Message.Split('\n')[0]}");
                        await Task.Delay(500 * attempt, timeout.Token);
                    }
                }
            });
        }

        /// <summary>
        /// Alguns vídeos trazem uma "lista de edição" no cabeçalho, e com ela o Windows abre o áudio mas não
        /// entrega som nenhum. O bloco é marcado como espaço livre, e o resto do arquivo fica como está.
        /// </summary>
        private static byte[] ForWindows(byte[] audio)
        {
            var header = audio.AsSpan().IndexOf("moof"u8);
            var edits = header < 0 ? -1 : audio.AsSpan(0, header).IndexOf("edts"u8);
            if (edits >= 0) "free"u8.CopyTo(audio.AsSpan(edits));
            return audio;
        }

        /// <summary>Áudio já carregado, ou nulo.</summary>
        public static byte[] Loaded(string videoId) =>
            videoId != null && Cache.TryGetValue(videoId, out var task) && task.IsCompletedSuccessfully ? task.Result : null;

        public static void Keep(params string[] videoIds)
        {
            foreach (var id in Cache.Keys.Where(k => !videoIds.Contains(k)).ToList()) Cache.Remove(id);
        }
    }

    /// <summary>Sons de aviso do site SIMP, mantidos só na memória.</summary>
    public static class Sounds
    {
        private static readonly string[] Add =
        {
            "https://user.uploads.dev/file/e73225c881fb859fb35f030a8f207696.mp3",
            "https://user.uploads.dev/file/c703c231e59ac6d670b45468a84831a5.mp3",
            "https://user.uploads.dev/file/809183ff60aa24a5c814009881715c54.mp3"
        };

        private static readonly string[] Empty =
        {
            "https://files.catbox.moe/d5u8m3.mp3", "https://files.catbox.moe/hxhg2l.mp3", "https://files.catbox.moe/xjed0e.mp3",
            "https://files.catbox.moe/szy7ht.mp3", "https://files.catbox.moe/sf07ho.mp3", "https://files.catbox.moe/petnkc.mp3"
        };

        private static readonly HttpClient Http = CreateClient();

        // O catbox derruba quem não se identifica.
        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0) DaeMusicas/1.0");
            return client;
        }
        private static readonly Random Random = new();
        private static readonly Dictionary<string, byte[]> Cache = new();

        /// <summary>Baixa todos os sons de uma vez, para tocarem na hora e não dependerem da internet depois.</summary>
        public static async Task Warm()
        {
            foreach (var url in Add.Concat(Empty))
                await Download(url);
        }

        private static async Task<byte[]> Download(string url)
        {
            if (Cache.TryGetValue(url, out var data)) return data;
            for (var attempt = 1; ; attempt++)
            {
                try { return Cache[url] = await Http.GetByteArrayAsync(url); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    if (attempt < 3) { await Task.Delay(1000 * attempt); continue; }
                    App.Log($"Som de aviso {url}: {ex.Message}");
                    return null;
                }
            }
        }

        public static async Task<byte[]> Get(bool empty)
        {
            var list = empty ? Empty : Add;
            var ready = list.Where(Cache.ContainsKey).ToList();
            return ready.Count > 0 ? Cache[ready[Random.Next(ready.Count)]] : await Download(list[Random.Next(list.Length)]);
        }
    }
}
