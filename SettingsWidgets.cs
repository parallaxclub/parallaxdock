using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ParallaxDock;

/// <summary>Страница «Виджеты» окна настроек: список виджетов и их параметры.</summary>
public partial class SettingsWindow
{
    private static readonly (string Label, string Tag)[] SizeOptions =
    {
        ("Мелкий", "0.8"), ("Обычный", "1"), ("Крупный", "1.3"), ("Огромный", "1.7")
    };

    private static readonly (string Label, string Tag)[] BackOptions =
    {
        ("Без фона", "0"), ("Лёгкий", "0.25"), ("Стекло", "0.45"), ("Плотный", "0.75")
    };

    private void AddClock_Click(object sender, RoutedEventArgs e) => AppInstance.AddWidget("clock");

    private void AddWeather_Click(object sender, RoutedEventArgs e) => AppInstance.AddWidget("weather");

    private void RebuildWidgets()
    {
        var list = ConfigStore.Config.Settings.Widgets;
        WidgetsEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        WidgetsPanel.Children.Clear();
        foreach (var w in list.ToList())
            WidgetsPanel.Children.Add(BuildWidgetCard(w));
    }

    private Style Res(string key) => (Style)FindResource(key);

    /// <summary>Тег варианта, ближайшего к текущему числовому значению.</summary>
    private static string Nearest((string Label, string Tag)[] options, double value)
    {
        string best = options[0].Tag;
        double bestDiff = double.MaxValue;
        foreach (var o in options)
        {
            double v = double.Parse(o.Tag, CultureInfo.InvariantCulture);
            double diff = Math.Abs(v - value);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = o.Tag;
            }
        }
        return best;
    }

    private UIElement ToggleRow(string title, string? hint, bool value, Action<bool> set)
    {
        var grid = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        left.Children.Add(new TextBlock { Text = title });
        if (hint != null)
        {
            left.Children.Add(new TextBlock
            {
                Text = hint,
                Style = Res("Subtle"),
                FontSize = 12,
                Margin = new Thickness(0, 2, 16, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }
        grid.Children.Add(left);

        var sw = new CheckBox { Style = Res("Switch"), IsChecked = value };
        sw.Click += (s, e) => set(sw.IsChecked == true);
        Grid.SetColumn(sw, 1);
        grid.Children.Add(sw);
        return grid;
    }

    private UIElement ChipRow(string title, string group, (string Label, string Tag)[] options,
        string current, Action<string> set)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 8) });

        var wrap = new WrapPanel();
        foreach (var (label, tag) in options)
        {
            var rb = new RadioButton
            {
                Style = Res("Chip"),
                Content = label,
                Tag = tag,
                GroupName = group,
                IsChecked = tag == current
            };
            string chosen = tag;
            rb.Click += (s, e) => set(chosen);
            wrap.Children.Add(rb);
        }
        panel.Children.Add(wrap);
        return panel;
    }

    private UIElement BuildWidgetCard(WidgetConfig w)
    {
        bool weather = w.Kind == "weather";

        var card = new Border { Style = Res("Card") };
        var stack = new StackPanel();
        card.Child = stack;

        // Заголовок карточки и кнопка «Убрать»
        var head = new DockPanel();
        var remove = new Button { Content = "Убрать", Style = Res("GhostButton") };
        DockPanel.SetDock(remove, System.Windows.Controls.Dock.Right);
        remove.Click += (s, e) => AppInstance.RemoveWidget(w);
        head.Children.Add(remove);
        head.Children.Add(new TextBlock
        {
            Text = weather ? "Погода" : "Часы",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(head);

        if (weather)
        {
            stack.Children.Add(BuildCityBlock(w));
            stack.Children.Add(ToggleRow("Прогноз на три дня", null, w.ShowForecast, v =>
            {
                w.ShowForecast = v;
                AppInstance.ApplyWidget(w);
            }));
        }
        else
        {
            stack.Children.Add(ToggleRow("24-часовой формат", null, w.Use24h, v =>
            {
                w.Use24h = v;
                AppInstance.ApplyWidget(w);
            }));
            stack.Children.Add(ToggleRow("Показывать секунды", null, w.ShowSeconds, v =>
            {
                w.ShowSeconds = v;
                AppInstance.ApplyWidget(w);
            }));
            stack.Children.Add(ToggleRow("Показывать дату", null, w.ShowDate, v =>
            {
                w.ShowDate = v;
                AppInstance.ApplyWidget(w);
            }));
        }

        stack.Children.Add(ChipRow("Размер", w.Id + "size", SizeOptions, Nearest(SizeOptions, w.Scale), tag =>
        {
            w.Scale = double.Parse(tag, CultureInfo.InvariantCulture);
            AppInstance.ApplyWidget(w);
        }));

        stack.Children.Add(ChipRow("Фон", w.Id + "back", BackOptions, Nearest(BackOptions, w.Opacity), tag =>
        {
            w.Opacity = double.Parse(tag, CultureInfo.InvariantCulture);
            AppInstance.ApplyWidget(w);
        }));

        if (weather)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Данные о погоде: Open-Meteo.com",
                Style = Res("Subtle"),
                FontSize = 11.5,
                Margin = new Thickness(0, 14, 0, 0)
            });
        }

        return card;
    }

    /// <summary>Поле «Город»: ищет по названию и даёт выбрать нужный вариант из списка.</summary>
    private UIElement BuildCityBlock(WidgetConfig w)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(new TextBlock { Text = "Город" });

        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var find = new Button { Content = "Найти", Style = Res("GhostButton") };
        DockPanel.SetDock(find, System.Windows.Controls.Dock.Right);
        var box = new TextBox { Text = w.City, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 32 };
        row.Children.Add(find);
        row.Children.Add(box);
        panel.Children.Add(row);

        var status = new TextBlock
        {
            Style = Res("Subtle"),
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Text = string.IsNullOrWhiteSpace(w.City)
                ? "Введи название города и нажми «Найти»."
                : "Сейчас выбран: " + w.City + ". Чтобы сменить, введи другой город и нажми «Найти»."
        };
        var results = new WrapPanel();
        panel.Children.Add(status);
        panel.Children.Add(results);

        async void Search()
        {
            string query = box.Text.Trim();
            if (query.Length < 2)
            {
                status.Text = "Введи название города.";
                return;
            }

            status.Text = "Ищу…";
            results.Children.Clear();

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var places = await WeatherService.SearchAsync(query, cts.Token);

                if (places.Count == 0)
                {
                    status.Text = "Ничего не нашлось. Попробуй написать название иначе.";
                    return;
                }

                status.Text = "Выбери свой город:";
                foreach (var place in places)
                {
                    var p = place;
                    var btn = new Button
                    {
                        Content = p.Label,
                        Style = Res("GhostButton"),
                        Margin = new Thickness(0, 6, 6, 0)
                    };
                    btn.Click += (s, e) =>
                    {
                        w.City = p.Name;
                        w.Latitude = p.Lat;
                        w.Longitude = p.Lon;
                        box.Text = p.Name;
                        results.Children.Clear();
                        status.Text = "Готово: " + p.Label;
                        AppInstance.ApplyWidget(w, reloadWeather: true);
                    };
                    results.Children.Add(btn);
                }
            }
            catch (Exception)
            {
                status.Text = "Не удалось связаться с сервисом. Проверь интернет и попробуй ещё раз.";
            }
        }

        find.Click += (s, e) => Search();
        box.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter) Search();
        };

        return panel;
    }
}
