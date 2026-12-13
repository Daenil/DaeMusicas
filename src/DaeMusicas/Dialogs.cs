using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DaeMusicas
{
    public static class Dialogs
    {
        private static Window Create(Window owner, string title, UIElement content, double width)
        {
            var window = new Window
            {
            Owner = owner,
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)Application.Current.FindResource("Panel"),
            Foreground = (Brush)Application.Current.FindResource("Text"),
            Content = content
            };
            App.DarkTitleBar(window);
            return window;
        }

        public static string Ask(Window owner, string title, string value)
        {
            var box = new TextBox { Text = value };
            var ok = new Button { Content = "Salvar", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(box);
            panel.Children.Add(ok);
            var window = Create(owner, title, panel, 420);
            ok.Click += (_, _) => window.DialogResult = true;
            window.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
            window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
            return window.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
        }

        public static Playlist Choose(Window owner, string title, IEnumerable<Playlist> playlists)
        {
            var panel = new StackPanel { Margin = new Thickness(16) };
            var window = Create(owner, title, panel, 320);
            Playlist chosen = null;
            foreach (var playlist in playlists)
            {
                var button = new Button { Content = playlist.Name, Margin = new Thickness(0, 0, 0, 6) };
                button.Click += (_, _) => { chosen = playlist; window.Close(); };
                panel.Children.Add(button);
            }
            window.ShowDialog();
            return chosen;
        }

        public static byte[] PickCover(Window owner, string query)
        {
            var box = new TextBox { Text = query };
            var search = new Button { Content = "Buscar", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
            var top = new DockPanel();
            DockPanel.SetDock(search, Dock.Right);
            top.Children.Add(search);
            top.Children.Add(box);
            var status = new TextBlock { Margin = new Thickness(0, 10, 0, 6), Foreground = (Brush)Application.Current.FindResource("Muted") };
            var results = new WrapPanel();
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(top);
            panel.Children.Add(status);
            panel.Children.Add(new ScrollViewer { Content = results, Height = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

            var window = Create(owner, "Escolher capa", panel, 660);
            byte[] chosen = null;

            async void Run()
            {
                search.IsEnabled = false;
                results.Children.Clear();
                status.Text = "Procurando…";
                var found = await Covers.Candidates(box.Text.Trim());
                foreach (var candidate in found)
                {
                    try
                    {
                        var image = new Image { Source = Covers.Decode(candidate.Image, 300), Width = 130, Height = 130, Stretch = Stretch.UniformToFill };
                        var card = new StackPanel { Width = 130 };
                        card.Children.Add(image);
                        card.Children.Add(new TextBlock { Text = candidate.Source, FontSize = 11, Margin = new Thickness(0, 4, 0, 0) });
                        card.Children.Add(new TextBlock { Text = candidate.Description, FontSize = 11, Opacity = 0.6 });
                        var button = new Button { Content = card, Padding = new Thickness(8), Margin = new Thickness(0, 0, 8, 8), ToolTip = candidate.Description };
                        button.Click += (_, _) => { chosen = candidate.Image; window.Close(); };
                        results.Children.Add(button);
                    }
                    catch (System.Exception ex) { App.Log("Capa ignorada: " + ex.Message); }
                }
                status.Text = results.Children.Count == 0 ? "Nada encontrado. Tente outro texto." : "Clique na capa que você quer.";
                search.IsEnabled = true;
            }

            search.Click += (_, _) => Run();
            window.Loaded += (_, _) => Run();
            window.ShowDialog();
            return chosen;
        }
    }
}
