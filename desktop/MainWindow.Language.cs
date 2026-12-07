using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace BasaltDesk;

public partial class MainWindow
{
    private readonly Dictionary<(DependencyObject Target, DependencyProperty Property), Caption> captions = [];

    private void Write(TextBlock block, Caption value) => SetCaption(block, TextBlock.TextProperty, value);
    private void Write(Button button, Caption value) => SetCaption(button, ContentControl.ContentProperty, value);

    private void SetCaption(DependencyObject target, DependencyProperty property, Caption value)
    {
        captions[(target, property)] = value;
        target.SetValue(property, value.ToString());
    }

    private void RefreshLanguage()
    {
        Language = XmlLanguage.GetLanguage(IsChinese ? "zh-CN" : "en-US");
        LanguageButton.Content = IsChinese ? "English" : "中文";
        foreach (var (slot, value) in captions) slot.Target.SetValue(slot.Property, value.ToString());
        Render();
        if (page == "logs") DrawLogs();
    }

    private void LanguageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            UiLanguage.Switch();
            RefreshLanguage();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Report(ex.Message); }
    }
}
