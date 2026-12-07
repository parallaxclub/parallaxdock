using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ParallaxDock;

public partial class RulesWindow : Window
{
    private readonly List<(string Key, CheckBox Box)> _boxes = new();

    public FenceRules Result { get; private set; } = new();

    public RulesWindow(FenceRules rules, string title)
    {
        InitializeComponent();

        Header.Text = $"Правила для «{title}»";

        foreach (var category in RuleCategories.All)
        {
            var box = new CheckBox
            {
                Content = category.Name,
                Style = (Style)Application.Current.FindResource("ChipCheck"),
                Margin = new Thickness(0, 0, 8, 8),
                IsChecked = rules.Categories.Contains(category.Key)
            };
            CategoryPanel.Children.Add(box);
            _boxes.Add((category.Key, box));
        }

        ExtBox.Text = rules.Extensions;
        MaskBox.Text = rules.NameMask;
    }

    protected override void OnSourceInitialized(System.EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Result = new FenceRules
        {
            Categories = _boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Key).ToList(),
            Extensions = ExtBox.Text.Trim(),
            NameMask = MaskBox.Text.Trim()
        };
        DialogResult = true;
    }
}
