using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Deskwise.Editor;

/// <summary>A setting the search can find: its name, the page and section it's in, and the control that shows it.</summary>
public sealed record SettingEntry(string Name, string Page, string PageName, string Section, FrameworkElement Target)
{
    public string Where => Section.Length > 0 ? $"{PageName} › {Section}" : PageName;
}

/// <summary>
/// The search box above the page list. It finds settings by the names shown on the pages themselves (headings, field
/// labels and checkboxes), so a new setting can be found without being listed anywhere.
/// </summary>
public partial class RulesEditorWindow
{
    List<SettingEntry>? _settings;
    HighlightAdorner? _highlight;
    (string Note, string Before)? _ruleNote; // the status line saying which rule a found setting is shown for

    /// <summary>Every setting the search knows, in page order.</summary>
    public IReadOnlyList<SettingEntry> Settings => _settings ??= CollectSettings();

    List<SettingEntry> CollectSettings()
    {
        var found = new List<SettingEntry>();
        object label = FindResource("FieldLabel"), section = FindResource("Section"), subsection = FindResource("Subsection");
        foreach (var (page, pageName, root) in Pages())
        {
            string major = "", heading = ""; // the last section, and the last heading of either size
            void Walk(DependencyObject parent)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<FrameworkElement>())
                {
                    if (child is TextBlock text)
                    {
                        bool isHeading = text.Style == section || text.Style == subsection;
                        if (!isHeading && text.Style != label) continue;
                        found.Add(new(text.Text, page, pageName, !isHeading ? heading : text.Style == subsection ? major : "", text));
                        if (isHeading) heading = text.Text;
                        if (text.Style == section) major = text.Text;
                    }
                    else if (child is CheckBox { Content: string name }) found.Add(new(name, page, pageName, heading, child));
                    else Walk(child);
                }
            }
            Walk(root);
        }
        return found;
    }

    IEnumerable<(string Page, string Name, ScrollViewer Root)> Pages()
    {
        foreach (ListBoxItem item in Nav.Items)
        {
            string page = (string)item.Tag;
            yield return (page, (string)item.Content, page switch
            {
                "rules" => RulePanel,
                "switcher" => PageSwitcher,
                "quick" => PageQuick,
                "desktops" => PageDesktops,
                "monitors" => PageMonitors,
                _ => PageAdvanced,
            });
        }
    }

    /// <summary>
    /// The settings that have every word of <paramref name="query"/> in their name, section or page, best first. At
    /// least one word has to be in the name or section, so a page's name alone doesn't list the whole page.
    /// </summary>
    public List<SettingEntry> FindSettings(string query)
    {
        static string Plain(string s) => s.Replace('’', '\'');
        static bool Has(string text, string word) => Plain(text).Contains(word, StringComparison.CurrentCultureIgnoreCase);
        static bool StartsAWord(string text, string word)
        {
            text = Plain(text);
            for (int i = 0; (i = text.IndexOf(word, i, StringComparison.CurrentCultureIgnoreCase)) >= 0; i++)
                if (i == 0 || !char.IsLetterOrDigit(text[i - 1])) return true;
            return false;
        }

        query = Plain(query).Trim();
        var words = query.Split([' ', '+', ',', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return Settings
            .Where(s => words.All(w => Has(s.Name, w) || Has(s.Section, w) || Has(s.PageName, w))
                        && words.Any(w => Has(s.Name, w) || Has(s.Section, w)))
            .OrderBy(s => Plain(s.Name).StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0
                        : words.All(w => StartsAWord(s.Name, w)) ? 1
                        : words.All(w => Has(s.Name, w)) ? 2 : 3)
            .ToList();
    }

    /// <summary>Goes to the setting's page, scrolls to it and marks it for a moment.</summary>
    public void ShowSetting(SettingEntry setting)
    {
        if (setting.Page == "rules")
        {
            _vm.Page = "rules";
            if (_vm.Rules.Count == 0)
            {
                _vm.Status = $"“{setting.Name}” is part of a rule. Add a rule to set it.";
                return;
            }
            _vm.Selected ??= _vm.Rules[0];
            string note = $"“{setting.Name}” is set for each rule. This is “{_vm.Selected.DisplayName}”.";
            ClearRuleNote();
            _ruleNote = (note, _vm.Status);
            _vm.Status = note;
        }
        else _vm.Page = setting.Page;

        UpdateLayout(); // the page may not have been shown before
        var scroller = Pages().First(p => p.Page == setting.Page).Root;
        var (host, area) = RowOf(setting.Target);
        double top = host.TransformToAncestor(scroller).TransformBounds(area).Top + scroller.VerticalOffset;
        scroller.ScrollToVerticalOffset(Math.Max(0, top - scroller.ViewportHeight / 3));
        UpdateLayout();
        Highlight(host, area);
    }

    /// <summary>Puts the status line back once another page or rule is showing, unless it has moved on by itself.</summary>
    void ClearRuleNote()
    {
        if (_ruleNote is { } r && _vm.Status == r.Note) _vm.Status = r.Before;
        _ruleNote = null;
    }

    /// <summary>The part of the page to mark: a field's label together with its control, or just the heading or checkbox.</summary>
    static (UIElement Host, Rect Area) RowOf(FrameworkElement target)
    {
        FrameworkElement cell = target;
        while (cell.Parent is StackPanel { Orientation: Orientation.Horizontal } panel) cell = panel;
        if (target is not CheckBox && cell.Parent is Grid grid)
        {
            var area = Rect.Empty;
            foreach (UIElement child in grid.Children)
                if (Grid.GetRow(child) == Grid.GetRow(cell) && child.IsVisible)
                    area.Union(child.TransformToAncestor(grid).TransformBounds(new Rect(child.RenderSize)));
            if (!area.IsEmpty) return (grid, area);
        }
        return (target, new Rect(target.RenderSize));
    }

    void Highlight(UIElement host, Rect area)
    {
        _highlight?.Remove();
        if (AdornerLayer.GetAdornerLayer(host) is not { } layer) return;
        var brush = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? SystemParameters.WindowGlassBrush;
        layer.Add(_highlight = new HighlightAdorner(host, layer, area, brush));
        _highlight.FadeOut();
    }

    /// <summary>An outline around a setting that fades away and then removes itself.</summary>
    sealed class HighlightAdorner : Adorner
    {
        readonly AdornerLayer _layer;
        readonly Rect _area;
        readonly Brush _brush;

        public HighlightAdorner(UIElement host, AdornerLayer layer, Rect area, Brush brush) : base(host)
        {
            (_layer, _area, _brush) = (layer, Rect.Inflate(area, 4, 2), brush);
            IsHitTestVisible = false;
        }

        public void FadeOut()
        {
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.6)) { BeginTime = TimeSpan.FromSeconds(1.8) };
            fade.Completed += (_, _) => Remove();
            BeginAnimation(OpacityProperty, fade);
        }

        public void Remove() => _layer.Remove(this);

        protected override void OnRender(DrawingContext dc) => dc.DrawRoundedRectangle(null, new Pen(_brush, 2), _area, 5, 5);
    }

    // ---------- The search box and its results ----------

    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool searching = SearchBox.Text.Trim().Length > 0;
        var results = FindSettings(SearchBox.Text);
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Nav.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        SearchResults.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoResults.Visibility = searching && results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchResults.ItemsSource = results;
        SearchResults.SelectedIndex = results.Count > 0 ? 0 : -1;
        if (results.Count > 0) SearchResults.ScrollIntoView(results[0]);
    }

    /// <summary>The arrows move through the results while the typing stays in the box.</summary>
    void Search_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int step = e.Key switch { Key.Down => 1, Key.Up => -1, _ => 0 };
        if (step != 0 && SearchResults.Items.Count > 0)
        {
            SearchResults.SelectedIndex = Math.Clamp(SearchResults.SelectedIndex + step, 0, SearchResults.Items.Count - 1);
            SearchResults.ScrollIntoView(SearchResults.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { OpenResult(SearchResults.SelectedItem); e.Handled = true; }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { SearchBox.Clear(); e.Handled = true; }
    }

    void SearchResults_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OpenResult(SearchResults.SelectedItem); e.Handled = true; }
        else if (e.Key == Key.Escape) { SearchBox.Clear(); SearchBox.Focus(); e.Handled = true; }
    }

    void SearchResults_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(SearchResults, source) is ListBoxItem item)
            OpenResult(item.Content);
    }

    void OpenResult(object? result)
    {
        if (result is not SettingEntry setting) return;
        SearchBox.Clear(); // back to the page list, which shows where the setting is
        ShowSetting(setting);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
