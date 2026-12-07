using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ParallaxDock;

/// <summary>
/// Окно «Оформление»: цвет и прозрачность заголовка и фона забора — независимо друг от друга.
/// Изменения применяются сразу; «Отмена» или закрытие крестиком возвращает исходный вид.
/// </summary>
public partial class AppearanceWindow : Window
{
    private static readonly string[] Presets =
    {
        "#000000", "#FFFFFF", "#6E6E6E", "#0B2A5B", "#0F4D36", "#3A1C6E", "#5A1218", "#7A4A00"
    };

    private readonly FenceConfig _cfg;
    private readonly Action _applyLive;

    private readonly FenceStyle _orig;
    private readonly bool _ready;

    public AppearanceWindow(FenceConfig cfg, Action applyLive)
    {
        InitializeComponent();

        _cfg = cfg;
        _applyLive = applyLive;
        _orig = FenceStyle.From(cfg);

        // Как открывать забор
        foreach (var chip in OpenModeChips.Children.OfType<RadioButton>())
            chip.IsChecked = chip.Tag is string m && m == ModeTag(cfg);
        UpdateOpenModeHint();

        // Форма и значки
        RadiusSlider.Value = Math.Clamp(cfg.CornerRadius, 0, 24);
        RadiusText.Text = $"{(int)RadiusSlider.Value} px";
        foreach (var chip in IconChips.Children.OfType<RadioButton>())
            chip.IsChecked = chip.Tag is string t && t == cfg.IconSize.ToString();
        SwNames.IsChecked = cfg.ShowNames;
        SwBorder.IsChecked = cfg.ShowBorder;

        if (ConfigStore.Config.Settings.BlurMode != BlurMode.None)
        {
            RadiusSlider.IsEnabled = false;
            RadiusHint.Visibility = Visibility.Visible;
        }

        _ready = true;

        new Section(TitleSection, cfg.TitleColor, cfg.TitleOpacity, (hex, opacity) =>
        {
            _cfg.TitleColor = hex;
            _cfg.TitleOpacity = opacity;
            _applyLive();
        });

        new Section(BodySection, cfg.TintColor, cfg.Opacity, (hex, opacity) =>
        {
            _cfg.TintColor = hex;
            _cfg.Opacity = opacity;
            _applyLive();
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        ConfigStore.Save();
    }

    private void Radius_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _cfg.CornerRadius = Math.Round(e.NewValue);
        RadiusText.Text = $"{(int)_cfg.CornerRadius} px";
        _applyLive();
    }

    private void OpenMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _cfg.OpenOnHover = tag != "click";
            _cfg.HoverCareful = tag == "careful";
            UpdateOpenModeHint();
            _applyLive();
        }
    }

    private static string ModeTag(FenceConfig c) =>
        !c.OpenOnHover ? "click" : c.HoverCareful ? "careful" : "hover";

    private void UpdateOpenModeHint()
    {
        OpenModeHint.Text = ModeTag(_cfg) switch
        {
            "hover" => "Забор раскрывается, как только курсор оказывается на нём, и сворачивается вскоре после ухода курсора. " +
                       "Двойной клик по заголовку оставит его раскрытым.",
            "careful" => "Забор раскрывается, только если курсор задержался на нём примерно полсекунды, а сворачивается чуть позже. " +
                         "Случайные пролёты мышки его не откроют. Двойной клик по заголовку оставит его раскрытым.",
            _ => "Свёрнутый забор раскрывается двойным кликом по заголовку."
        };
    }

    private void IconSize_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out int size))
        {
            _cfg.IconSize = size;
            _applyLive();
        }
    }

    private void Names_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _cfg.ShowNames = SwNames.IsChecked == true;
        _applyLive();
    }

    private void Border_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _cfg.ShowBorder = SwBorder.IsChecked == true;
        _applyLive();
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).ApplyStyleToAll(_cfg);
        ShowStatus("Готово: все остальные заборы оформлены так же.");
    }

    private void DefaultNew_Click(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).SetNewFenceStyle(_cfg);
        ShowStatus("Готово: новые заборы будут создаваться с таким оформлением.");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);

        if (DialogResult != true)
        {
            _orig.ApplyTo(_cfg);
            _applyLive();
        }
    }

    /// <summary>Один блок настроек: цвет (образцы, hex, палитра) + ползунок прозрачности.</summary>
    private sealed class Section
    {
        private static readonly Brush LineBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x5C));

        private readonly TextBox _hexBox = new()
        {
            Width = 92,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };

        private readonly Border _preview = new()
        {
            Width = 26,
            Height = 26,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };

        private readonly Slider _slider = new()
        {
            Minimum = 0,
            Maximum = 98,
            Width = 250,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        private readonly TextBlock _valueText = new()
        {
            Width = 44,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        private readonly Action<string, double> _changed;
        private string _hex;
        private double _opacity;   // 0..1, где 1 = полностью непрозрачный
        private bool _syncing;

        public Section(Panel host, string hex, double opacity, Action<string, double> changed)
        {
            _changed = changed;
            _hex = Normalize(hex) ?? "#000000";
            _opacity = Math.Clamp(opacity, 0.02, 1.0);

            // Строка цвета
            var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            colorRow.Children.Add(new TextBlock { Text = "Цвет:", Width = 100, VerticalAlignment = VerticalAlignment.Center });
            colorRow.Children.Add(_preview);
            colorRow.Children.Add(_hexBox);
            var pick = new Button { Content = "Палитра…", Style = (Style)Application.Current.FindResource("GhostButton"), Margin = new Thickness(0) };
            pick.Click += (s, e) => PickColor();
            colorRow.Children.Add(pick);
            host.Children.Add(colorRow);

            // Готовые цвета
            var swatches = new WrapPanel { Margin = new Thickness(100, 0, 0, 8) };
            foreach (var preset in Presets)
            {
                string p = preset;
                var swatch = new Border
                {
                    Width = 24,
                    Height = 24,
                    Margin = new Thickness(0, 0, 6, 6),
                    CornerRadius = new CornerRadius(7),
                    BorderBrush = LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = p,
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p))
                };
                swatch.MouseLeftButtonUp += (s, e) => SetColor(p);
                swatches.Children.Add(swatch);
            }
            host.Children.Add(swatches);

            // Прозрачность: 0% = сплошной, 98% = почти невидимый
            var opacityRow = new StackPanel { Orientation = Orientation.Horizontal };
            opacityRow.Children.Add(new TextBlock { Text = "Прозрачность:", Width = 100, VerticalAlignment = VerticalAlignment.Center });
            opacityRow.Children.Add(_slider);
            opacityRow.Children.Add(_valueText);
            host.Children.Add(opacityRow);

            _hexBox.LostFocus += (s, e) => ApplyHexText();
            _hexBox.KeyDown += (s, e) => { if (e.Key == Key.Enter) ApplyHexText(); };
            _slider.ValueChanged += (s, e) =>
            {
                if (_syncing) return;
                _opacity = Math.Clamp(1.0 - _slider.Value / 100.0, 0.02, 1.0);
                _valueText.Text = $"{(int)_slider.Value}%";
                _changed(_hex, _opacity);
            };

            Refresh();
        }

        private void Refresh()
        {
            _syncing = true;
            _hexBox.Text = _hex;
            _preview.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_hex));
            _slider.Value = Math.Round((1.0 - _opacity) * 100);
            _valueText.Text = $"{(int)_slider.Value}%";
            _syncing = false;
        }

        private void SetColor(string hex)
        {
            _hex = hex;
            Refresh();
            _changed(_hex, _opacity);
        }

        private void ApplyHexText()
        {
            string? normalized = Normalize(_hexBox.Text);
            if (normalized == null)
            {
                _hexBox.Text = _hex; // некорректный ввод — возвращаем прежнее значение
                return;
            }
            if (normalized != _hex) SetColor(normalized);
        }

        private void PickColor()
        {
            var current = (Color)ColorConverter.ConvertFromString(_hex);
            using var dialog = new System.Windows.Forms.ColorDialog
            {
                FullOpen = true,
                Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B)
            };

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                SetColor($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}");
        }

        private static string? Normalize(string text)
        {
            try
            {
                string t = text.Trim();
                if (t.Length == 6 && !t.StartsWith('#')) t = "#" + t;
                var c = (Color)ColorConverter.ConvertFromString(t);
                return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            }
            catch
            {
                return null;
            }
        }
    }
}
