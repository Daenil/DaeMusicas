using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DaeMusicas
{
    /// <summary>
    /// Comandos do chat, chamados pelo Mix It Up. A resposta é o texto que o bot manda;
    /// quando começa com "ERRO:", o comando pode devolver os Reias. Usar só na thread da UI.
    /// </summary>
    public class SimpChat
    {
        private readonly Player _player;

        public SimpChat(Player player) => _player = player;

        private Library Library => _player.Library;
        private SimpData Simp => Library.Simp;

        public async Task<string> Run(string command, string user, string text, bool owner = false)
        {
            user = (user ?? "").Trim().TrimStart('@');
            text = (text ?? "").Trim();
            var at = user.Length > 0 ? $"@{user} " : "";
            var queue = _player.QueueTracks.ToList();
            var playing = Library.IsSimpActive ? queue.FirstOrDefault(t => t.Id == _player.CurrentTrackId) : null;

            static string By(Track t) =>
                string.IsNullOrEmpty(t.Requester) ? "do rádio" : $"pedido por {t.Requester}" + (t.Radio ? " (rádio)" : "");

            switch (command)
            {
                case "atual":
                    return playing == null ? $"{at}nenhuma música tocando no SIMP agora."
                        : $"{at}tocando agora: \"{playing.Title}\", {By(playing)}.";

                case "lista":
                    if (queue.Count == 0) return $"{at}a fila está vazia.";
                    var next = queue.FirstOrDefault(t => t.Id != _player.CurrentTrackId);
                    var total = queue.Count == 1 ? "1 música na fila" : $"{queue.Count} músicas na fila";
                    return next == null ? $"{at}{total}." : $"{at}{total}. Próxima: \"{next.Title}\", {By(next)}.";

                case "banir":
                case "desbanir":
                    var target = text.Split(' ')[0].TrimStart('@');
                    if (target.Length == 0) return "ERRO: diga quem. Exemplo: @usuario";
                    if (command == "banir")
                    {
                        _player.BanUser(target);
                        return $"{at}@{target} não pode mais pedir músicas.";
                    }
                    var removed = Simp.BannedUsers.RemoveAll(u => u.Equals(target, StringComparison.OrdinalIgnoreCase));
                    Library.Save();
                    return removed > 0 ? $"{at}@{target} pode pedir músicas de novo." : $"ERRO: @{target} não está banido.";
            }

            if (!Library.IsSimpActive) return $"ERRO: {at}o SIMP está fechado agora.";

            switch (command)
            {
                case "pular":
                    if (_player.CurrentTrackId == null) return $"ERRO: {at}não há música para pular.";
                    _player.Next();
                    return $"{at}pulou a música.";

                case "trocar":
                    return _player.ShuffleQueue() ? $"{at}fila embaralhada."
                        : $"ERRO: {at}a fila precisa ter pelo menos 2 músicas esperando.";

                case "pedir":
                    return await Request(user, text, owner);

                default:
                    return "ERRO: comando desconhecido.";
            }
        }

        private async Task<string> Request(string user, string text, bool owner)
        {
            var name = user.Length > 0 ? user : "Você";
            var at = user.Length > 0 ? $"@{user} " : "";

            string Refusal()
            {
                if (Simp.BannedUsers.Contains(name, StringComparer.OrdinalIgnoreCase)) return $"ERRO: {at}você não pode pedir músicas.";
                var mine = _player.QueueTracks.Count(t => !t.Radio && string.Equals(t.Requester, name, StringComparison.OrdinalIgnoreCase));
                return !owner && mine >= Simp.MaxPerUser ? $"ERRO: {at}você já tem o máximo de {Simp.MaxPerUser} músicas na fila." : null;
            }

            if (text.Length == 0) return $"ERRO: {at}diga o nome da música ou mande o link do YouTube.";
            if (Refusal() is { } refused) return refused;

            var limit = TimeSpan.FromMinutes(Simp.MaxMinutes);
            bool Banned(VideoInfo v) => Simp.BannedSongs.Any(s => s.VideoId == v.Id);
            bool Fits(VideoInfo v) => v.Duration > TimeSpan.Zero && v.Duration <= limit;
            Track Queued(VideoInfo v) => _player.QueueTracks.FirstOrDefault(t => !t.Radio && t.VideoId == v.Id);
            static string Clock(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";
            string Problem(VideoInfo v) =>
                v.Duration == TimeSpan.Zero || v.Duration.TotalHours > 24 ? $"\"{v.Title}\" é uma transmissão ao vivo"
                : v.Duration > limit ? $"\"{v.Title}\" tem {Clock(v.Duration)} e o limite é de {Simp.MaxMinutes} minutos"
                : Banned(v) ? $"\"{v.Title}\" está banida"
                : null;
            string Repeated(VideoInfo v) => Queued(v) is { } t ? $"ERRO: {at}\"{v.Title}\" já está na fila, pedida por {t.Requester}." : null;

            try
            {
                // O Mix It Up desiste da resposta depois de 10 segundos.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
                VideoInfo video;
                var id = YouTube.LinkId(text);
                if (id != null)
                {
                    var checking = YouTube.Check(id, timeout.Token);
                    video = await YouTube.Get(id, timeout.Token);
                    if (Problem(video) is { } problem) return $"ERRO: {at}{problem}.";
                    if (Repeated(video) is { } again) return again;
                    await checking;
                }
                else if (Regex.IsMatch(text, @"^\s*(https?://|www\.)", RegexOptions.IgnoreCase))
                    return $"ERRO: {at}esse link não é do YouTube. Mande um link do YouTube ou o nome da música.";
                else
                {
                    VideoInfo refusedFirst = null;
                    video = await YouTube.Search(text, v =>
                    {
                        if (Fits(v) && !Banned(v)) return true;
                        refusedFirst ??= v;
                        return false;
                    }, timeout.Token);
                    if (video == null)
                        return refusedFirst == null
                            ? $"ERRO: {at}não achei nenhum vídeo com \"{text}\"."
                            : $"ERRO: {at}nenhum resultado serve: {Problem(refusedFirst)}.";
                    if (Repeated(video) is { } again) return again;
                    await YouTube.Check(video.Id, timeout.Token);
                }

                // Outro pedido pode ter entrado enquanto este era pesquisado.
                if (!Library.IsSimpActive) return $"ERRO: {at}o SIMP está fechado agora.";
                if (Refusal() is { } late) return late;
                if (Repeated(video) is { } twice) return twice;

                var position = _player.Enqueue(video, name);
                return $"{at}adicionou \"{video.Title}\" na posição {position}.";
            }
            catch (Exception ex)
            {
                App.Log($"Pedido \"{text}\": {ex.Message}");
                return $"ERRO: {at}{YouTube.Describe(ex)}.";
            }
        }
    }
}
