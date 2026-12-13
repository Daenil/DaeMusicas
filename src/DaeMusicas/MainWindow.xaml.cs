using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DaeMusicas
{
    public class TrackRow : INotifyPropertyChanged
    {
        private ImageSource _cover;
        private bool _current;
        private string _title;

        public string Id { get; init; }
        public string Path { get; init; }
        public string Level { get; init; }
        public int Number { get; init; }
        public string Title { get => _title; set { _title = value; Raise(nameof(Title)); } }
        public ImageSource Cover { get => _cover; set { _cover = value; Raise(nameof(Cover)); } }
        public bool IsCurrent { get => _current; set { _current = value; Raise(nameof(IsCurrent)); } }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public partial class MainWindow : Window
    {
        private readonly Server _server;
        private readonly Forms.NotifyIcon _tray;
        private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Dictionary<string, (int Version, ImageSource Image)> _thumbnails = new();
        private readonly Queue<Track> _coverQueue = new();
        private List<TrackRow> _rows = new();
        private readonly TextBlock _equalizerStatus = new() { FontSize = 12, Margin = new Thickness(0, 2, 0, 4), TextWrapping = TextWrapping.Wrap };
        private readonly System.Threading.CancellationTokenSource _closing = new();
        private bool _analyzing;
        private object _simpState;
        private bool ViewingSimp => View.Id == Library.SimpId;
        private string _viewPlaylistId;
        private string _nowKey;
        private bool _refreshing, _updatingBar, _fetchingCovers, _quitting;

        public Player Player { get; }
        private Library Lib => Player.Library;
        private Settings Settings => Player.Settings;
        private Playlist View => Lib.FindPlaylist(_viewPlaylistId) ?? Lib.Current;

        public MainWindow()
        {
            Player = new Player(Library.Load());
            InitializeComponent();
            App.DarkTitleBar(this);
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/daemusicas.ico"));

            _viewPlaylistId = Lib.CurrentPlaylistId;
            _server = new Server(Player, Dispatcher);
            _tray = CreateTray();
            _save.Tick += (_, _) => { _save.Stop(); Lib.Save(); };

            var lastPlaylist = Lib.CurrentPlaylistId;
            Player.Changed += () =>
            {
                // Se a playlist mudou por fora (Stream Deck, chat), a janela acompanha.
                if (lastPlaylist != Lib.CurrentPlaylistId)
                {
                    lastPlaylist = _viewPlaylistId = Lib.CurrentPlaylistId;
                    RefreshAll();
                }
                UpdateBar();
                QueueSave();
            };
            Player.Progress += UpdateBar;
            SimpArea.Attach(Player, Thumbnail, QueueSave);
            Player.Changed += () =>
            {
                // Atualiza "carregando / tocando / pausado" na tela do SIMP.
                var state = (Player.Loading, Player.IsPlaying, Player.CurrentTrackId);
                if (SimpArea.IsVisible && !Equals(state, _simpState)) { _simpState = state; SimpArea.Refresh(); }
            };
            Player.QueueChanged += () =>
            {
                QueueSave();
                _nowKey = null;
                RefreshAll();
                _server.BroadcastLibrary();
            };

            Player.Failed += message => { StatusText.Text = message; SimpArea?.ShowNotice(message, error: true); };

            Drop += OnDrop;
            RefreshAll();
            UpdateBar();
            _ = StartServer();
            QueueCovers(Lib.Tracks.Where(t => !t.CoverSearched));
            _equalizerStatus.Foreground = (Brush)FindResource("Muted");
            AnalyzeVolumes();
        }

        // ---------- Equalizador ----------

        /// <summary>Mede, uma música por vez e em baixa prioridade, as que ainda não têm volume conhecido.</summary>
        private async void AnalyzeVolumes()
        {
            if (_analyzing) return;
            _analyzing = true;
            var failed = new HashSet<string>();
            while (Settings.Equalizer && !_quitting)
            {
                var pending = Lib.Tracks.Where(t => t.Path != null && t.Lufs == null && !failed.Contains(t.Id)).ToList();
                if (pending.Count == 0) break;
                var track = pending.FirstOrDefault(t => t.Id == Player.CurrentTrackId) ?? pending[0];
                _equalizerStatus.Text = $"Analisando o volume… faltam {pending.Count}. Pode continuar usando o programa.";
                try
                {
                    var (lufs, peak) = await MeasureInBackground(track.Path);
                    track.Lufs = lufs;
                    track.Peak = peak;
                    QueueSave();
                    if (track.Id == Player.CurrentTrackId) Player.RefreshGain();
                    if (!ViewingSimp) RefreshTracks(); // mostra o ajuste ao lado da música
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    failed.Add(track.Id);
                    App.Log($"Volume de {track.Title}: {ex.Message}");
                }
            }
            _analyzing = false;
            _equalizerStatus.Text = !Settings.Equalizer ? ""
                : failed.Count > 0 ? $"{failed.Count} música(s) não puderam ser analisadas e tocam sem ajuste."
                : "Todas as músicas analisadas.";
        }

        private Task<(double, double)> MeasureInBackground(string path)
        {
            var result = new TaskCompletionSource<(double, double)>(TaskCreationOptions.RunContinuationsAsynchronously);
            new System.Threading.Thread(() =>
            {
                try { result.SetResult(Loudness.Measure(AudioEngine.FromFile(path), _closing.Token)); }
                catch (OperationCanceledException) { result.SetCanceled(); }
                catch (Exception ex) { result.SetException(ex); }
            })
            { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
            return result.Task;
        }

        private async Task StartServer()
        {
            try { await _server.Start(); }
            catch (Exception ex)
            {
                App.Log("Servidor local não iniciou: " + ex);
                StatusText.Text = $"A porta {Settings.Port} está ocupada: overlay, Stream Deck e Mix It Up não vão funcionar. Troque a porta nas Configurações e reabra o DaeMusicas.";
            }
        }

        private void QueueSave() { _save.Stop(); _save.Start(); }

        private void LibraryChanged()
        {
            Lib.Prune();
            Lib.Save();
            RefreshAll();
            _server.BroadcastLibrary();
        }

        // ---------- Bandeja ----------

        private Forms.NotifyIcon CreateTray()
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/daemusicas.ico")).Stream;
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Abrir DaeMusicas", null, (_, _) => ShowFromTray());
            menu.Items.Add("Tocar / pausar", null, (_, _) => Player.Toggle());
            menu.Items.Add("Próxima", null, (_, _) => Player.Next());
            menu.Items.Add("Anterior", null, (_, _) => Player.Previous());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Sair", null, (_, _) => Quit());
            var tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(stream), Text = "DaeMusicas", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowFromTray(); };
            return tray;
        }

        public void ShowFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_quitting && Settings.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnClosing(e);
            if (!_quitting) Quit();
        }

        public async void Quit()
        {
            if (_quitting) return;
            _quitting = true;
            _closing.Cancel();
            _tray.Visible = false;
            _tray.Dispose();
            _save.Stop();
            Lib.Save();
            Player.Dispose();
            await _server.DisposeAsync();
            Application.Current.Shutdown();
        }

        // ---------- Listas ----------

        private ImageSource Thumbnail(Track track)
        {
            if (track.CoverVersion == 0) return null;
            if (_thumbnails.TryGetValue(track.Id, out var cached) && cached.Version == track.CoverVersion) return cached.Image;
            try
            {
                var image = Covers.Decode(File.ReadAllBytes(Library.CoverPath(track.Id)), 112);
                _thumbnails[track.Id] = (track.CoverVersion, image);
                return image;
            }
            catch (Exception) { return null; }
        }

        private void RefreshAll()
        {
            _refreshing = true;
            PlaylistList.Items.Clear();
            foreach (var playlist in Lib.LocalPlaylists)
            {
                var item = new ListBoxItem
                {
                    Tag = playlist.Id,
                    Content = new TextBlock { Text = (playlist.Id == Lib.CurrentPlaylistId ? "▶  " : "") + playlist.Name }
                };
                PlaylistList.Items.Add(item);
                if (playlist.Id == View.Id) PlaylistList.SelectedItem = item;
            }
            _refreshing = false;
            // Como a logo do site: "Simp" com o ponto colorido (branco quando o botão está roxo).
            var logo = new TextBlock { FontFamily = (FontFamily)FindResource("Logo"), FontSize = 17, FontWeight = FontWeights.ExtraBold };
            logo.Inlines.Add(new Run((Lib.IsSimpActive ? "▶  " : "") + "Simp"));
            var dot = new Run(".");
            if (!Lib.IsSimpActive) dot.Foreground = new SolidColorBrush(Color.FromRgb(0x5E, 0x6C, 0xFF));
            logo.Inlines.Add(dot);
            SimpButton.Content = logo;
            SimpButton.Background = (Brush)FindResource(ViewingSimp ? "Accent" : "Raised");
            ShowMain();
            if (ViewingSimp) SimpArea.Refresh();
            else RefreshTracks();
        }

        private void RefreshTracks()
        {
            var view = View;
            var selected = TrackList.SelectedItems.Cast<TrackRow>().Select(r => r.Id).ToHashSet();
            var all = Lib.TracksOf(view).ToList();
            var filter = SearchBox.Text.Trim();
            _rows = all.Select((t, i) => new TrackRow
            {
                Id = t.Id, Path = t.Path, Number = i + 1,
                Level = SimpView.LevelText(Player, t), Title = t.Title, Cover = Thumbnail(t),
                IsCurrent = t.Id == Player.CurrentTrackId && view.Id == Lib.CurrentPlaylistId
            }).Where(r => filter.Length == 0 || r.Title.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToList();

            TrackList.ItemsSource = _rows;
            foreach (var row in _rows.Where(r => selected.Contains(r.Id))) TrackList.SelectedItems.Add(row);
            PlaylistTitle.Text = view.Name;
            PlaylistInfo.Text = all.Count == 1 ? "1 música" : $"{all.Count} músicas";
            EmptyHint.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateBar()
        {
            _updatingBar = true;
            var track = Player.CurrentTrack;
            NowTitle.Text = track?.Title ?? "Nada tocando";
            NowTitle.ToolTip = track?.Title;

            var key = $"{track?.Id}:{track?.CoverVersion}";
            if (key != _nowKey)
            {
                _nowKey = key;
                var cover = track == null ? null : Thumbnail(track);
                NowCover.Background = cover == null ? Brushes.Transparent : new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
                foreach (var row in _rows) row.IsCurrent = row.Id == track?.Id && View.Id == Lib.CurrentPlaylistId;
            }

            PlayButton.Content = Player.IsPlaying ? "" : "";
            var accent = (Brush)FindResource("Accent");
            var normal = (Brush)FindResource("Muted");
            ShuffleButton.Foreground = Settings.Shuffle ? accent : normal;
            RepeatButton.Content = Settings.Repeat == "one" ? "" : "";
            RepeatButton.Foreground = Settings.Repeat == "off" ? normal : accent;
            RepeatButton.ToolTip = Settings.Repeat == "one" ? "Repetindo a música" : Settings.Repeat == "off" ? "Sem repetição" : "Repetindo a playlist";
            MuteButton.Content = Settings.Muted || Settings.Volume == 0 ? "" : "";
            VolumeSlider.Value = Settings.Volume;
            VolumeText.Text = Settings.Volume + "%";

            var loaded = track != null && Player.Duration > TimeSpan.Zero;
            if (!SeekSlider.IsMouseCaptureWithin)
                SeekSlider.Value = loaded ? Player.Position / Player.Duration : 0;
            ElapsedText.Text = Format(loaded ? Player.Position : TimeSpan.Zero);
            DurationText.Text = Format(loaded ? Player.Duration : TimeSpan.Zero);
            _updatingBar = false;
        }

        private static string Format(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";

        // ---------- Player ----------

        private void PlayPause(object sender, RoutedEventArgs e) => Player.Toggle();
        private void Next(object sender, RoutedEventArgs e) => Player.Next();
        private void Previous(object sender, RoutedEventArgs e) => Player.Previous();
        private void Shuffle(object sender, RoutedEventArgs e) => Player.ToggleShuffle();
        private void Repeat(object sender, RoutedEventArgs e) => Player.CycleRepeat();
        private void Mute(object sender, RoutedEventArgs e) => Player.ToggleMute();

        private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_updatingBar && IsInitialized) Player.SetVolume((int)Math.Round(e.NewValue));
        }

        private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_updatingBar && IsInitialized && Player.CurrentTrack != null) Player.Seek(Player.Duration * e.NewValue);
        }

        // ---------- Playlists ----------

        private string SelectedPlaylistId => (PlaylistList.SelectedItem as ListBoxItem)?.Tag as string;

        private void PlaylistSelected(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshing || SelectedPlaylistId == null) return;
            var leavingSimp = ViewingSimp;
            _viewPlaylistId = SelectedPlaylistId;
            ShowSettings(false);
            if (leavingSimp) RefreshAll();
            else RefreshTracks();
        }

        /// <summary>Abre o SIMP e passa a tocar os pedidos do chat.</summary>
        private void OpenSimp(object sender, RoutedEventArgs e)
        {
            _viewPlaylistId = Library.SimpId;
            ShowSettings(false);
            if (!Lib.IsSimpActive) Player.SelectPlaylist(Library.SimpId, startPlaying: true);
            RefreshAll();
        }

        private void NewPlaylist(object sender, RoutedEventArgs e)
        {
            var name = Dialogs.Ask(this, "Nova playlist", "");
            if (name == null) return;
            var playlist = new Playlist { Name = name };
            Lib.Playlists.Add(playlist);
            _viewPlaylistId = playlist.Id;
            ShowSettings(false);
            LibraryChanged();
        }

        private void PlayPlaylist(object sender, RoutedEventArgs e)
        {
            Player.SelectPlaylist(View.Id, startPlaying: true);
            RefreshAll();
        }

        private void RenamePlaylist(object sender, RoutedEventArgs e)
        {
            var playlist = View;
            var name = Dialogs.Ask(this, "Renomear playlist", playlist.Name);
            if (name == null) return;
            playlist.Name = name;
            LibraryChanged();
            Player.NotifyChanged();
        }

        private void DeletePlaylist(object sender, RoutedEventArgs e)
        {
            if (ViewingSimp) return;
            if (Lib.LocalPlaylists.Count() == 1) { StatusText.Text = "É preciso manter pelo menos uma playlist."; return; }
            var playlist = View;
            if (MessageBox.Show(this, $"Excluir a playlist “{playlist.Name}”?\nOs arquivos de música não são apagados.", "DaeMusicas",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (playlist.Id == Lib.CurrentPlaylistId)
                Player.SelectPlaylist(Lib.LocalPlaylists.First(p => p != playlist).Id, startPlaying: false);
            Lib.Playlists.Remove(playlist);
            _viewPlaylistId = Lib.CurrentPlaylistId;
            LibraryChanged();
        }

        // ---------- Faixas ----------

        private List<Track> Selected => TrackList.SelectedItems.Cast<TrackRow>().OrderBy(r => r.Number)
            .Select(r => Lib.Find(r.Id)).Where(t => t != null).ToList();

        private void Import(IEnumerable<string> paths)
        {
            if (ViewingSimp) { SimpArea.ShowNotice("No SIMP só entram pedidos do YouTube. Escolha uma playlist para adicionar arquivos.", error: true); return; }
            var added = Lib.Import(paths, View);
            StatusText.Text = added.Count == 0 ? "Nenhuma música nova encontrada." : $"{added.Count} música(s) adicionada(s).";
            LibraryChanged();
            QueueCovers(added.Where(t => !t.CoverSearched));
            AnalyzeVolumes();
        }

        private void AddFiles(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Title = "Adicionar músicas",
                Filter = "Músicas|" + string.Join(";", Library.Extensions.Select(x => "*" + x))
            };
            if (dialog.ShowDialog(this) == true) Import(dialog.FileNames);
        }

        private void AddFolder(object sender, RoutedEventArgs e)
        {
            using var dialog = new Forms.FolderBrowserDialog { Description = "Adicionar pasta de músicas", UseDescriptionForTitle = true };
            if (dialog.ShowDialog() == Forms.DialogResult.OK) Import(new[] { dialog.SelectedPath });
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                ShowSettings(false);
                Import(paths);
            }
        }

        private void SearchChanged(object sender, TextChangedEventArgs e) => RefreshTracks();

        private void TrackDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(TrackList, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: TrackRow row })
            {
                Player.Play(row.Id, View.Id);
                RefreshAll();
            }
        }

        private void TrackKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete) RemoveSelected(sender, e);
            else if (e.Key == Key.Enter) PlaySelected(sender, e);
        }

        private void PlaySelected(object sender, RoutedEventArgs e)
        {
            if (Selected.FirstOrDefault() is { } track)
            {
                Player.Play(track.Id, View.Id);
                RefreshAll();
            }
        }

        private void RemoveSelected(object sender, RoutedEventArgs e)
        {
            var ids = Selected.Select(t => t.Id).ToList();
            if (ids.Count == 0) return;
            Player.Remove(View, ids);
            LibraryChanged();
        }

        private void RenameTrack(object sender, RoutedEventArgs e)
        {
            if (Selected.FirstOrDefault() is not { } track) return;
            var name = Dialogs.Ask(this, "Nome da música (o arquivo não muda)", track.Title);
            if (name == null) return;
            track.Title = name;
            LibraryChanged();
            Player.NotifyChanged();
        }

        private void Move(int step)
        {
            var ids = View.TrackIds;
            var selected = Selected.Select(t => t.Id).ToList();
            if (step > 0) selected.Reverse();
            foreach (var id in selected)
            {
                var from = ids.IndexOf(id);
                var to = from + step;
                if (to < 0 || to >= ids.Count || selected.Contains(ids[to])) continue;
                (ids[from], ids[to]) = (ids[to], ids[from]);
            }
            LibraryChanged();
        }

        private void MoveUp(object sender, RoutedEventArgs e) => Move(-1);
        private void MoveDown(object sender, RoutedEventArgs e) => Move(1);

        private void AddToPlaylist(object sender, RoutedEventArgs e)
        {
            var tracks = Selected;
            var others = Lib.LocalPlaylists.Where(p => p.Id != View.Id).ToList();
            if (tracks.Count == 0) return;
            if (others.Count == 0) { StatusText.Text = "Crie outra playlist primeiro."; return; }
            var target = Dialogs.Choose(this, "Adicionar à playlist", others);
            if (target == null) return;
            foreach (var track in tracks.Where(t => !target.TrackIds.Contains(t.Id))) target.TrackIds.Add(track.Id);
            LibraryChanged();
        }

        // ---------- Capas ----------

        private async void QueueCovers(IEnumerable<Track> tracks)
        {
            foreach (var track in tracks.ToList()) _coverQueue.Enqueue(track);
            if (_fetchingCovers) return;
            _fetchingCovers = true;
            while (_coverQueue.Count > 0 && !_quitting)
            {
                var track = _coverQueue.Dequeue();
                if (Lib.Find(track.Id) == null) continue;
                StatusText.Text = $"Procurando capas… faltam {_coverQueue.Count + 1}";
                try
                {
                    if (await Covers.FindAndSave(track, Settings.OnlineCovers)) CoverChanged(track);
                    track.CoverSearched = true;
                }
                catch (Exception ex) { App.Log($"Capa de {track.Title}: {ex.Message}"); }
                QueueSave();
                if (_coverQueue.Count == 0) StatusText.Text = "";
            }
            _fetchingCovers = false;
        }

        private void CoverChanged(Track track)
        {
            // Valor sempre novo, para o overlay e o Stream Deck recarregarem a imagem.
            track.CoverVersion = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % int.MaxValue);
            _thumbnails.Remove(track.Id);
            if (_rows.FirstOrDefault(r => r.Id == track.Id) is { } row) row.Cover = Thumbnail(track);
            _nowKey = null;
            QueueSave();
            _server.BroadcastLibrary();
            UpdateBar();
        }

        private void PickCover(object sender, RoutedEventArgs e)
        {
            if (Selected.FirstOrDefault() is not { } track) return;
            var image = Dialogs.PickCover(this, Covers.CleanQuery(track.Title));
            if (image != null && Covers.Save(track.Id, image)) CoverChanged(track);
        }

        private void CoverFromFile(object sender, RoutedEventArgs e)
        {
            if (Selected.FirstOrDefault() is not { } track) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Imagens|*.png;*.jpg;*.jpeg;*.bmp;*.gif" };
            if (dialog.ShowDialog(this) == true && Covers.Save(track.Id, File.ReadAllBytes(dialog.FileName))) CoverChanged(track);
        }

        // ---------- Configurações ----------

        private void ToggleSettings(object sender, RoutedEventArgs e) => ShowSettings(SettingsView.Visibility != Visibility.Visible);

        private void ShowSettings(bool show)
        {
            if (show)
                SettingsPage.Build(SettingsPanel, Player, _server, () => QueueCovers(Lib.Tracks.Where(t => t.CoverVersion == 0)),
                    _equalizerStatus, AnalyzeVolumes);
            SettingsView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            SettingsButton.Content = show ? "‹ Voltar às músicas" : "Configurações";
            ShowMain();
            if (!show) RefreshAll(); // o equalizador pode ter mudado
        }

        // Mostra a tela certa: configurações, SIMP ou a playlist.
        private void ShowMain()
        {
            var settings = SettingsView.Visibility == Visibility.Visible;
            SimpArea.Visibility = !settings && ViewingSimp ? Visibility.Visible : Visibility.Collapsed;
            LibraryView.Visibility = !settings && !ViewingSimp ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
