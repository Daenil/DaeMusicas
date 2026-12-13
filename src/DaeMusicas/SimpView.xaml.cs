using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DaeMusicas
{
    /// <summary>Tela do SIMP: busca com sugestões, música atual, fila, ajustes e banidos.</summary>
    public partial class SimpView : UserControl
    {
        private record QueueRow(string Id, int Number, string Title, string Who, string Length, string Level, ImageSource Cover);
        private record Suggestion(string Id, string Title, string Detail, bool Blocked, ImageSource Thumb);

        private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(10) };
        private CancellationTokenSource _search;
        private Player _player;
        private Func<Track, ImageSource> _cover;
        private Action _save;

        public SimpView()
        {
            InitializeComponent();
            _typing.Tick += (_, _) => { _typing.Stop(); Suggest(); };
            _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); Notice.Visibility = Visibility.Collapsed; };
        }

        public void Attach(Player player, Func<Track, ImageSource> cover, Action save)
        {
            (_player, _cover, _save) = (player, cover, save);
        }

        private SimpData Simp => _player.Library.Simp;

        private static string Clock(int seconds) => seconds > 0 ? $"{seconds / 60}:{seconds % 60:00}" : "";

        /// <summary>Quanto o equalizador mexe no volume desta música.</summary>
        public static string LevelText(Player player, Track track)
        {
            if (!player.Settings.Equalizer) return "";
            if (track.Lufs == null) return track.Id == player.CurrentTrackId ? "analisando…" : "a analisar";
            var db = 20 * Math.Log10(Loudness.Gain(track));
            return Math.Abs(db) < 0.5 ? "volume ok" : $"volume {(db > 0 ? "+" : "−")}{Math.Abs(db):0} dB";
        }

        public void Refresh()
        {
            var active = _player.Library.IsSimpActive;
            var tracks = _player.QueueTracks.ToList();
            var current = active ? tracks.FirstOrDefault(t => t.Id == _player.CurrentTrackId) : null;
            var image = current == null ? null : _cover(current);
            NowArt.Background = image == null ? Brushes.Transparent : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            NowLabel.Text = current == null ? "NADA TOCANDO" : _player.Loading ? "CARREGANDO…" : _player.IsPlaying ? "TOCANDO AGORA" : "PAUSADO";
            NowTitle.Text = current?.Title ?? "Esperando pedidos do chat";
            NowDetail.Text = current == null ? "Os pedidos aparecem aqui."
                : string.Join("  ·  ", new[] { Who(current), Clock(current.Seconds), LevelText(_player, current) }.Where(x => x.Length > 0));

            var waiting = tracks.Where(t => t != current).ToList();
            QueueCaption.Text = waiting.Count == 0 ? "A SEGUIR" : $"A SEGUIR  ·  {waiting.Count}";
            var selected = (Queue.SelectedItem as QueueRow)?.Id;
            var rows = waiting.Select((t, i) => new QueueRow(t.Id, i + 1, t.Title, Who(t), Clock(t.Seconds), LevelText(_player, t), _cover(t))).ToList();
            Queue.ItemsSource = rows;
            Queue.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);
            var next = _player.Library.Find(Simp.NextRadio);
            EmptyQueue.Text = waiting.Count > 0 ? ""
                : next != null ? $"Nenhum pedido esperando.\nDepois desta, o rádio toca “{next.Title}”."
                : "Nenhum pedido esperando.";

            MaxMinutesText.Text = Simp.MaxMinutes.ToString();
            MaxPerUserText.Text = Simp.MaxPerUser.ToString();
            RadioSwitch.IsChecked = Simp.Radio;
            AddSoundSwitch.IsChecked = Simp.AddSound;
            EmptySoundSwitch.IsChecked = Simp.EmptySound;
            EqualizerNote.Text = _player.Settings.Equalizer
                ? "Equalizador ligado: cada música é analisada antes de tocar e o ajuste aparece ao lado dela."
                : "Equalizador desligado (ligue em Configurações).";
            BuildBanned();
        }

        private static string Who(Track track) =>
            !track.Radio ? "pedido por " + track.Requester
            : string.IsNullOrEmpty(track.Requester) ? "📻 Rádio" : $"📻 Rádio  ·  pedido por {track.Requester}";

        private void BuildBanned()
        {
            var total = Simp.BannedUsers.Count + Simp.BannedSongs.Count;
            BannedCaption.Text = total == 0 ? "BANIDOS" : $"BANIDOS  ·  {total}";
            Banned.Children.Clear();

            void Row(string text, Action undo)
            {
                var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var button = new Button { Content = "Liberar", Style = (Style)Resources["Small"], Margin = new Thickness(6, 0, 0, 0) };
                button.Click += (_, _) => { undo(); _save(); Refresh(); };
                DockPanel.SetDock(button, Dock.Right);
                line.Children.Add(button);
                line.Children.Add(new TextBlock { Text = text, ToolTip = text, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
                Banned.Children.Add(line);
            }

            foreach (var user in Simp.BannedUsers.ToList()) Row("@" + user, () => Simp.BannedUsers.Remove(user));
            foreach (var song in Simp.BannedSongs.ToList()) Row("♪ " + song.Title, () => Simp.BannedSongs.Remove(song));
            if (total == 0)
                Banned.Children.Add(new TextBlock { Text = "Ninguém e nenhuma música.", FontSize = 12, Foreground = (Brush)FindResource("Muted") });
        }

        public void ShowNotice(string message, bool error)
        {
            var color = (Color)ColorConverter.ConvertFromString(error ? "#F87171" : "#4ADE80");
            Notice.Background = new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B));
            Notice.BorderBrush = new SolidColorBrush(Color.FromArgb(110, color.R, color.G, color.B));
            NoticeText.Foreground = new SolidColorBrush(color);
            NoticeText.Text = message;
            Notice.Visibility = Visibility.Visible;
            _noticeTimer.Stop();
            _noticeTimer.Start();
        }

        // ---------- Busca ----------

        private void InputChanged(object sender, TextChangedEventArgs e)
        {
            Placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
            _search?.Cancel();
            _typing.Stop();
            var text = Input.Text.Trim();
            if (text.Length < 3 || text.Contains("://") || YouTube.LinkId(text) != null) { Suggestions.IsOpen = false; return; }
            _typing.Start();
        }

        private async void Suggest()
        {
            var text = Input.Text.Trim();
            var search = _search = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            SuggestionList.ItemsSource = null;
            SuggestionStatus.Text = "Procurando…";
            SuggestionStatus.Visibility = Visibility.Visible;
            Suggestions.IsOpen = true;
            try
            {
                var found = await YouTube.Suggest(text, 6, search.Token);
                if (search != _search || search.IsCancellationRequested) return;
                SuggestionList.ItemsSource = found.Select(Describe).ToList();
                SuggestionStatus.Text = "Nenhum vídeo com esse nome.";
                SuggestionStatus.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Log($"Sugestões: {ex.Message}");
                if (search == _search) SuggestionStatus.Text = $"Não deu para buscar: {YouTube.Describe(ex)}.";
            }
        }

        private Suggestion Describe(VideoInfo video)
        {
            var seconds = (int)video.Duration.TotalSeconds;
            var problem = seconds == 0 || seconds > 86400 ? "ao vivo"
                : video.Duration > TimeSpan.FromMinutes(Simp.MaxMinutes) ? $"{Clock(seconds)} passa do limite de {Simp.MaxMinutes} min"
                : Simp.BannedSongs.Any(s => s.VideoId == video.Id) ? "banida" : null;
            return new Suggestion(video.Id, video.Title, problem ?? $"{video.Author}  ·  {Clock(seconds)}", problem != null,
                new BitmapImage(new Uri($"https://i.ytimg.com/vi/{video.Id}/mqdefault.jpg")));
        }

        private void InputKey(object sender, KeyEventArgs e)
        {
            var count = SuggestionList.Items.Count;
            if (e.Key == Key.Down && Suggestions.IsOpen && count > 0) SuggestionList.SelectedIndex = Math.Min(SuggestionList.SelectedIndex + 1, count - 1);
            else if (e.Key == Key.Up && Suggestions.IsOpen && count > 0) SuggestionList.SelectedIndex = Math.Max(SuggestionList.SelectedIndex - 1, 0);
            else if (e.Key == Key.Escape) Suggestions.IsOpen = false;
            else if (e.Key == Key.Enter)
            {
                if (Suggestions.IsOpen && SuggestionList.SelectedItem is Suggestion chosen) Add("https://youtu.be/" + chosen.Id);
                else Add(Input.Text);
            }
            else return;
            e.Handled = true;
        }

        private void SuggestionClick(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(SuggestionList, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: Suggestion chosen })
                Add("https://youtu.be/" + chosen.Id);
        }

        private void AddClick(object sender, RoutedEventArgs e) => Add(Input.Text);

        private async void Add(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) { Input.Focus(); return; }
            _typing.Stop();
            _search?.Cancel();
            Suggestions.IsOpen = false;
            AddButton.IsEnabled = false;
            ShowNotice("Adicionando…", error: false);
            var answer = await new SimpChat(_player).Run("pedir", "Daenil", text, owner: true);
            AddButton.IsEnabled = true;
            var failed = answer.StartsWith("ERRO:");
            var message = answer.Replace("ERRO: ", "").Replace("@Daenil ", "");
            ShowNotice(char.ToUpper(message[0]) + message[1..], failed);
            if (!failed)
            {
                Input.Clear();
                _typing.Stop();
            }
        }

        // ---------- Fila ----------

        private Track Selected => Queue.SelectedItem is QueueRow row ? _player.Library.Find(row.Id) : null;

        private void Shuffle(object sender, RoutedEventArgs e)
        {
            if (!_player.ShuffleQueue()) ShowNotice("Precisa de pelo menos 2 músicas esperando para embaralhar.", error: true);
        }

        private void Clear(object sender, RoutedEventArgs e) => _player.ClearQueue();
        private void QueueDoubleClick(object sender, MouseButtonEventArgs e) { if (Selected is { } t) _player.PlayNow(t.Id); }
        private void PlayItem(object sender, RoutedEventArgs e) { if (Selected is { } t) _player.PlayNow(t.Id); }
        private void RemoveItem(object sender, RoutedEventArgs e) { if (Selected is { } t) _player.Remove(_player.Library.SimpQueue, new[] { t.Id }); }
        private void BanSong(object sender, RoutedEventArgs e) { if (Selected is { } t) _player.BanSong(t); }
        private void BanUser(object sender, RoutedEventArgs e) { if (Selected is { Radio: false } t) _player.BanUser(t.Requester); }

        private void QueueKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete) RemoveItem(sender, e);
            else if (e.Key == Key.Enter) PlayItem(sender, e);
        }

        // ---------- Ajustes ----------

        private void Step(object sender, RoutedEventArgs e)
        {
            var tag = (string)((Button)sender).Tag;
            var delta = tag.EndsWith('+') ? 1 : -1;
            if (tag.StartsWith("min")) Simp.MaxMinutes = Math.Clamp(Simp.MaxMinutes + delta, 1, 180);
            else Simp.MaxPerUser = Math.Clamp(Simp.MaxPerUser + delta, 1, 50);
            _save();
            Refresh();
        }

        private void RadioClick(object sender, RoutedEventArgs e)
        {
            _player.SetRadio(RadioSwitch.IsChecked == true);
            _save();
            Refresh();
        }

        private void SoundClick(object sender, RoutedEventArgs e)
        {
            Simp.AddSound = AddSoundSwitch.IsChecked == true;
            Simp.EmptySound = EmptySoundSwitch.IsChecked == true;
            if (Simp.AddSound || Simp.EmptySound) _ = Sounds.Warm();
            _save();
        }
    }
}
