using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DaeMusicas
{
    /// <summary>Servidor local (só 127.0.0.1) usado pelo overlay, pelo plugin do Stream Deck e pelo Mix It Up.</summary>
    public class Server : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly Player _player;
        private readonly Dispatcher _ui;
        private readonly SimpChat _chat;
        private readonly ConcurrentDictionary<Guid, Channel<string>> _clients = new();
        private readonly CancellationTokenSource _closing = new();
        private WebApplication _app;
        private string _state = "{}";

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public Server(Player player, Dispatcher ui)
        {
            _player = player;
            _ui = ui;
            _chat = new SimpChat(player);
            Port = player.Settings.Port;
        }

        public async Task Start()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(BaseUrl);
            _app = builder.Build();
            _app.UseWebSockets();

            // Bloqueia páginas da internet de comandarem o player pelo navegador.
            _app.Use(async (context, next) =>
            {
                var request = context.Request;
                var host = request.Host.Value;
                var origin = request.Headers.Origin.ToString();
                var site = request.Headers["Sec-Fetch-Site"].ToString();
                var hostOk = host == $"127.0.0.1:{Port}" || host == $"localhost:{Port}";
                var originOk = origin.Length == 0 || origin == $"http://127.0.0.1:{Port}" || origin == $"http://localhost:{Port}";
                if (!hostOk || !originOk || site is "cross-site" or "same-site")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next();
            });

            _app.MapGet("/", () => Results.Redirect("/overlay"));
            _app.MapGet("/overlay", () => Results.Stream(typeof(Server).Assembly.GetManifestResourceStream("overlay.html"), "text/html; charset=utf-8"));
            _app.MapGet("/api/state", () => Results.Text(_state, "application/json"));
            _app.MapGet("/api/library", () => OnUi(LibraryJson).ContinueWith(t => Results.Text(t.Result, "application/json")));
            _app.MapGet("/api/cover/{id}", (string id) => Guid.TryParseExact(id, "N", out _) && File.Exists(Library.CoverPath(id))
                ? Results.File(Library.CoverPath(id), "image/png")
                : Results.NotFound());
            _app.MapGet("/audio/{id}", async (string id) =>
            {
                var (path, videoId) = await OnUi(() => _player.Library.Find(id) is { } t ? (t.Path, t.VideoId) : (null, null));
                if (videoId != null)
                {
                    var audio = await OnUi(() => YouTube.Loaded(videoId));
                    return audio != null ? Results.Bytes(audio, "audio/mp4", enableRangeProcessing: true) : Results.NotFound();
                }
                return path != null && File.Exists(path)
                    ? Results.File(path, Mime(path), enableRangeProcessing: true)
                    : Results.NotFound();
            });
            _app.MapMethods("/api/command/{name}", new[] { "GET", "POST" }, async (string name, string id, string playlist) =>
                await OnUi(() => Execute(name, id, playlist)) ? Results.Ok() : Results.NotFound());
            _app.MapMethods("/api/mixitup/play", new[] { "GET", "POST" }, (Delegate)MixItUpPlay); // sem o cast, a resposta é descartada
            _app.MapGet("/api/mixitup/atual", () => OnUi(() => _player.CurrentTrack?.Title ?? "Nenhuma música tocando")
                .ContinueWith(t => Results.Text(t.Result, "text/plain; charset=utf-8")));
            // Comandos do SIMP chamados pelo Mix It Up: ?user=$username e o texto no corpo ($allargs).
            _app.MapMethods("/api/simp/{command}", new[] { "GET", "POST" }, (Delegate)SimpCommand);
            _app.MapGet("/sfx/{token}", () => OnUi(() => _player.SoundData).ContinueWith(t => t.Result != null
                ? Results.Bytes(t.Result, "audio/mpeg")
                : Results.NotFound()));
            _app.Map("/ws", WebSocketClient);

            _player.Changed += Broadcast;
            _player.Progress += Broadcast;
            Broadcast();
            await _app.StartAsync();
        }

        private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            ".m4a" or ".mp4" => "audio/mp4",
            ".aac" => "audio/aac",
            _ => "application/octet-stream"
        };

        private Task<T> OnUi<T>(Func<T> action) => _ui.InvokeAsync(action).Task;

        private static async Task<string> Text(HttpContext context)
        {
            var query = context.Request.Query["q"].ToString();
            if (query.Length == 0 && context.Request.ContentLength is null or > 0)
            {
                var buffer = new char[2000];
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                query = new string(buffer, 0, await reader.ReadBlockAsync(buffer, 0, buffer.Length));
            }
            query = query.Trim().Trim('"');
            if (query.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(query);
                    query = doc.RootElement.TryGetProperty("q", out var q) ? q.GetString() ?? "" : "";
                }
                catch (JsonException) { }
            }
            return query;
        }

        private async Task<IResult> SimpCommand(HttpContext context, string command)
        {
            var user = context.Request.Query["user"].ToString();
            var text = await Text(context);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var answer = await _ui.InvokeAsync(() => _chat.Run(command, user, text)).Task.Unwrap();
            // Fica no registro para saber se uma demora foi do programa ou do Mix It Up.
            App.Log($"Chat {command} de {user}: {clock.Elapsed.TotalSeconds:0.0}s — {answer}");
            return Results.Text(answer, "text/plain; charset=utf-8");
        }

        private async Task<IResult> MixItUpPlay(HttpContext context)
        {
            var query = await Text(context);

            // A resposta sempre começa com "Tocando" quando dá certo; o Mix It Up devolve o item caso contrário.
            var answer = await OnUi(() =>
            {
                if (_player.Library.IsSimpActive) return "ERRO: o SIMP está tocando agora.";
                var track = _player.Search(query);
                if (track == null) return "ERRO: música não encontrada.";
                return _player.Play(track.Id) ? $"Tocando: {track.Title}" : "ERRO: não consegui abrir essa música.";
            });
            return Results.Text(answer, "text/plain; charset=utf-8");
        }

        private bool Execute(string name, string id, string playlist)
        {
            switch (name)
            {
                case "playpause": _player.Toggle(); break;
                case "next": _player.Next(); break;
                case "previous": _player.Previous(); break;
                case "random": _player.Random(); break;
                case "volumeup": _player.SetVolume(_player.Settings.Volume + 5); break;
                case "volumedown": _player.SetVolume(_player.Settings.Volume - 5); break;
                case "mute": _player.ToggleMute(); break;
                case "shuffle": _player.ToggleShuffle(); break;
                case "repeat": _player.CycleRepeat(); break;
                case "stop": _player.Stop(); break;
                case "radio": _player.SetRadio(!_player.Library.Simp.Radio); break;
                case "playlist":
                    if (_player.Library.FindPlaylist(playlist) == null) return false;
                    _player.SelectPlaylist(playlist, startPlaying: true);
                    break;
                case "track":
                    // Apertar de novo na música que já é a atual alterna play/pause.
                    var sameQueue = playlist == null || playlist == _player.Library.CurrentPlaylistId;
                    if (id != null && id == _player.CurrentTrackId && sameQueue) _player.Toggle();
                    else return _player.Play(id, playlist);
                    break;
                default: return false;
            }
            return true;
        }

        private string LibraryJson()
        {
            var library = _player.Library;
            return JsonSerializer.Serialize(new
            {
                type = "library",
                playlists = library.Playlists.Select(p => new
                {
                    p.Id,
                    p.Name,
                    tracks = library.TracksOf(p).Select(t => new { t.Id, t.Title, t.CoverVersion })
                })
            }, Json);
        }

        private string StateJson()
        {
            var track = _player.CurrentTrack;
            var settings = _player.Settings;
            var next = _player.PeekNext();
            var previous = _player.PeekPrevious();
            return JsonSerializer.Serialize(new
            {
                type = "state",
                nextId = next?.Id,
                nextCoverVersion = next?.CoverVersion ?? 0,
                previousId = previous?.Id,
                previousCoverVersion = previous?.CoverVersion ?? 0,
                playing = _player.IsPlaying,
                trackId = track?.Id,
                title = track?.Title,
                coverVersion = track?.CoverVersion ?? 0,
                position = _player.Position.TotalSeconds,
                duration = _player.Duration.TotalSeconds,
                volume = settings.Volume,
                muted = settings.Muted,
                shuffle = settings.Shuffle,
                repeat = settings.Repeat,
                playlistId = _player.Library.CurrentPlaylistId,
                playlistName = _player.Library.Current.Name,
                overlayAudio = settings.OverlayAudio,
                trackGain = _player.TrackGain(track),
                overlay = settings.Overlay,
                seekToken = _player.SeekToken,
                previewToken = _player.PreviewToken,
                requester = track != null && _player.Library.IsSimpActive ? track.Requester : null,
                loading = _player.Loading,
                soundToken = _player.SoundToken,
                radio = _player.Library.Simp.Radio,
                fromRadio = track?.Radio == true && _player.Library.IsSimpActive
            }, Json);
        }

        private void Broadcast()
        {
            _state = StateJson();
            foreach (var client in _clients.Values) client.Writer.TryWrite(_state);
        }

        /// <summary>Avisa os clientes de que playlists, faixas ou capas mudaram.</summary>
        public void BroadcastLibrary()
        {
            var json = LibraryJson();
            foreach (var client in _clients.Values) client.Writer.TryWrite(json);
            Broadcast();
        }

        private async Task WebSocketClient(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _closing.Token);
            var id = Guid.NewGuid();
            var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
            queue.Writer.TryWrite(await OnUi(LibraryJson));
            queue.Writer.TryWrite(_state);
            _clients[id] = queue;

            var sending = Task.Run(async () =>
            {
                await foreach (var message in queue.Reader.ReadAllAsync(cancel.Token))
                    await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancel.Token);
            });

            try
            {
                var buffer = new byte[1024];
                while (socket.State == WebSocketState.Open)
                {
                    var received = await socket.ReceiveAsync(buffer, cancel.Token);
                    if (received.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            finally
            {
                _clients.TryRemove(id, out _);
                cancel.Cancel();
                try { await sending; }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _closing.Cancel();
            if (_app != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _app.StopAsync(timeout.Token);
                await _app.DisposeAsync();
            }
        }
    }
}
