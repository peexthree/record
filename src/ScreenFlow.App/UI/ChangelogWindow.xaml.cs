using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScreenFlow.App.UI;

public partial class ChangelogWindow : Window
{
    public ChangelogWindow()
    {
        InitializeComponent();
        LoadChangelog();
    }

    private void LoadChangelog()
    {
        string markdown = ReadEmbeddedChangelog();
        foreach (var rawLine in markdown.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            if (string.IsNullOrWhiteSpace(line) || line == "---" || line.StartsWith("# Changelog") || line.StartsWith("Все заметные") || line.StartsWith("Формат версий"))
                continue;

            if (line.StartsWith("## "))
            {
                ContentPanel.Children.Add(new TextBlock
                {
                    Text = line[3..].Trim(),
                    FontSize = 15,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 165, 250)),
                    Margin = new Thickness(0, ContentPanel.Children.Count > 0 ? 14 : 0, 0, 6)
                });
            }
            else if (line.StartsWith("### "))
            {
                ContentPanel.Children.Add(new TextBlock
                {
                    Text = line[4..].Trim(),
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153)),
                    Margin = new Thickness(0, 6, 0, 3)
                });
            }
            else if (line.StartsWith("- "))
            {
                string clean = line[2..].Replace("**", "").Replace("`", "");
                ContentPanel.Children.Add(new TextBlock
                {
                    Text = "• " + clean,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 2, 0, 2)
                });
            }
            else
            {
                string clean = line.Replace("**", "").Replace("`", "");
                ContentPanel.Children.Add(new TextBlock
                {
                    Text = clean,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(16, 1, 0, 1)
                });
            }
        }
    }

    private static string ReadEmbeddedChangelog()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("ScreenFlow.CHANGELOG.md");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        catch { }
        return "## [Нет данных]\n- Файл истории изменений не найден.";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
