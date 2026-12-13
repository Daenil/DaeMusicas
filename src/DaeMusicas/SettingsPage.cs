using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DaeMusicas
{
    public static class SettingsPage
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static void Build(StackPanel panel, Player player, Server server, Action fetchMissingCovers,
            TextBlock equalizerStatus, Action analyzeVolumes)
        {
            var settings = player.Settings;
            var overlay = settings.Overlay;
            panel.Children.Clear();
            Brush Resource(string key) => (Brush)Application.Current.FindResource(key);

            void Add(UIElement element) => panel.Children.Add(element);
            void Title(string text) => Add(new TextBlock { Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 22, 0, 8) });
            void Note(string text) => Add(new TextBlock { Text = text, Foreground = Resource("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8) });

            CheckBox Check(string text, bool value, Action<bool> set)
            {
                var box = new CheckBox { Content = text, IsChecked = value };
                box.Click += (_, _) => { set(box.IsChecked == true); player.NotifyChanged(); };
                Add(box);
                return box;
            }

            FrameworkElement Row(string label, UIElement control)
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                row.Children.Add(new TextBlock { Text = label, Width = 170, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(control);
                Add(row);
                return row;
            }

            void Text(string label, string value, Action<string> set)
            {
                var box = new TextBox { Text = value, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
                box.TextChanged += (_, _) => { set(box.Text); player.NotifyChanged(); };
                Row(label, box);
            }

            void Number(string label, int value, int min, int max, string unit, Action<int> set)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                var shown = new TextBlock { Text = value + unit, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = 220, VerticalAlignment = VerticalAlignment.Center };
                slider.ValueChanged += (_, e) =>
                {
                    var v = (int)Math.Round(e.NewValue);
                    shown.Text = v + unit;
                    set(v);
                    player.NotifyChanged();
                };
                line.Children.Add(slider);
                line.Children.Add(shown);
                Row(label, line);
            }

            void Choice(string label, string value, (string Value, string Name)[] options, Action<string> set)
            {
                var line = new WrapPanel();
                foreach (var option in options)
                {
                    var button = new Button { Content = option.Name, Tag = option.Value, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 5, 10, 5) };
                    button.Click += (_, _) =>
                    {
                        set((string)button.Tag);
                        foreach (Button other in line.Children) other.Background = Resource(other == button ? "Accent" : "Raised");
                        player.NotifyChanged();
                    };
                    if (option.Value == value) button.Background = Resource("Accent");
                    line.Children.Add(button);
                }
                Row(label, line);
            }

            void Copyable(string label, string value)
            {
                var line = new DockPanel();
                var button = new Button { Content = "Copiar", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
                button.Click += (_, _) => { Clipboard.SetDataObject(value); button.Content = "Copiado!"; };
                DockPanel.SetDock(button, Dock.Right);
                line.Children.Add(button);
                line.Children.Add(new TextBox { Text = value, IsReadOnly = true, Width = 340 });
                Row(label, line);
            }

            // Equalizador (liga/desliga em formato de interruptor)
            Title("Equalizador de volume");
            var toggle = new CheckBox
            {
                Content = "Deixar todas as músicas com o mesmo volume médio",
                IsChecked = settings.Equalizer,
                Style = (Style)Application.Current.FindResource("Switch")
            };
            toggle.Click += (_, _) =>
            {
                settings.Equalizer = toggle.IsChecked == true;
                player.RefreshGain();
                if (settings.Equalizer) analyzeVolumes();
                else equalizerStatus.Text = "";
            };
            Add(toggle);
            Add(equalizerStatus);

            // Saídas
            Title("Saída de áudio");
            Note("Marque uma ou várias. Todas tocam ao mesmo tempo.");
            var devices = AudioEngine.Devices();
            foreach (var device in devices)
            {
                Check(device.Name, settings.Outputs.Contains(device.Id), on =>
                {
                    settings.Outputs.Remove(device.Id);
                    if (on) settings.Outputs.Add(device.Id);
                    player.ApplyOutputs();
                });
            }
            Check("Overlay do OBS (o som sai pela fonte de navegador)", settings.OverlayAudio, on => settings.OverlayAudio = on);
            Note("No OBS, marque “Controlar áudio via OBS” nas propriedades da fonte para a música ter um canal no mixer.");

            // Overlay
            Title("Overlay do OBS");
            Note("No OBS: Fontes → + → Navegador. Cole a URL, com largura 1920 e altura 1080.");
            Copyable("URL do overlay", server.BaseUrl + "/overlay");
            Choice("Posição", overlay.Position, new[] { ("bottom-left", "Inferior esq."), ("bottom-right", "Inferior dir."), ("top-left", "Superior esq."), ("top-right", "Superior dir.") }, v => overlay.Position = v);
            Choice("Cor de destaque", overlay.AccentColor, new[] { ("#8B5CF6", "Roxo"), ("#3B82F6", "Azul"), ("#14B8A6", "Turquesa"), ("#22C55E", "Verde"), ("#F59E0B", "Laranja"), ("#EC4899", "Rosa"), ("#EF4444", "Vermelho") }, v => overlay.AccentColor = v);
            Text("Cor de destaque (código)", overlay.AccentColor, v => { if (IsColor(v)) overlay.AccentColor = v; });
            Text("Cor do fundo (código)", overlay.BackgroundColor, v => { if (IsColor(v)) overlay.BackgroundColor = v; });
            Text("Texto de cima", overlay.Label, v => overlay.Label = v);
            Number("Opacidade do fundo", overlay.Opacity, 0, 100, "%", v => overlay.Opacity = v);
            Number("Tamanho", overlay.Scale, 50, 200, "%", v => overlay.Scale = v);
            Number("Tempo na tela", overlay.Seconds, 0, 30, " s (0 = sempre)", v => overlay.Seconds = v);
            Check("Mostrar capa", overlay.ShowCover, v => overlay.ShowCover = v);
            Check("Mostrar barra de progresso", overlay.ShowProgress, v => overlay.ShowProgress = v);
            var preview = new Button { Content = "Testar overlay", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            preview.Click += (_, _) => player.PreviewOverlay();
            Add(preview);

            // Mix It Up
            Title("Mix It Up");
            Note("Na ação Web Request, use método POST com o corpo $allargs. A resposta começa com “Tocando” quando dá certo. O passo a passo está no README.");
            Copyable("Pedir música (POST)", server.BaseUrl + "/api/mixitup/play");
            Copyable("Música atual (GET)", server.BaseUrl + "/api/mixitup/atual");

            // Geral
            Title("Geral");
            Number("Transição entre músicas", settings.FadeMs, 0, 3000, " ms", v => settings.FadeMs = v);
            Check("Buscar capas na internet (envia o nome do arquivo ao iTunes, Deezer e YouTube)", settings.OnlineCovers, v =>
            {
                settings.OnlineCovers = v;
                if (v) fetchMissingCovers();
            });
            Check("Fechar a janela mantém o DaeMusicas na bandeja", settings.CloseToTray, v => settings.CloseToTray = v);
            Check("Abrir já minimizado na bandeja", settings.StartMinimized, v => settings.StartMinimized = v);

            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                Check("Iniciar junto com o Windows", key?.GetValue("DaeMusicas") != null, on =>
                {
                    using var run = Registry.CurrentUser.CreateSubKey(RunKey);
                    if (on) run.SetValue("DaeMusicas", $"\"{Environment.ProcessPath}\" --minimized");
                    else run.DeleteValue("DaeMusicas", false);
                });
            }
            Text("Porta local (reabra o app)", settings.Port.ToString(), v => { if (int.TryParse(v, out var port) && port is > 1023 and < 65536) settings.Port = port; });
        }

        private static bool IsColor(string value) =>
            value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);
    }
}
