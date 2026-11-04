#nullable disable
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Rockwall;
using Rockwall2.Editor.Mapper;
using System.Collections.Generic;
using System.Linq;

namespace Rockwall2;

/// <summary>
/// Archetypes in the inspector (docs/archetypes-plan.md, step 2). For a class with presets
/// (Data/archetypes.json, <see cref="ArchetypeData"/>): a key the entity leaves blank shows the value it inherits,
/// grey, with "Inherited from city_watch" in the help; a key it overrides gets a Reset that blanks it again; the
/// "Archetype" key is a dropdown of the class's presets; inherited keys are grey in the list. A class without presets
/// is left exactly as upstream shows it. Two one-line hooks in RefreshPropertySelection call in here.
/// </summary>
public partial class EntityInspectorWindow
{
    const double InheritedOpacity = 0.5;
    bool archetypeListHooked;

    static string OwnValue(EntityReference e, string key) =>
        e.Properties != null ? FindValue(e.Properties, key) : null;

    static string FindValue(EntityProperty[] props, string key)
    {
        foreach (var p in props) if (p.Name == key) return p.Value;
        return null;
    }

    bool HasArchetypes() => entityRefs.Length > 0 && entityRefs.All(e => ArchetypeData.HasPresets(e.EntityName));

    /// <summary>True when every selected entity leaves this key blank and its preset supplies it.</summary>
    bool IsInheritedKey(string key)
    {
        if (!HasArchetypes()) return false;
        foreach (var e in entityRefs)
        {
            if (!string.IsNullOrWhiteSpace(OwnValue(e, key))) return false;
            if (key == ArchetypeData.Key) continue;   // blank Archetype = the class's base preset
            if (ArchetypeData.For(e)?.TryGet(key, out _, out _) != true) return false;
        }
        return true;
    }

    /// <summary>Hook: greys the list's inherited keys (the realized items now, recycled ones as they come).</summary>
    void ArchetypeMarkList()
    {
        if (!archetypeListHooked)
        {
            archetypeListHooked = true;
            propertyList.ContainerPrepared += (_, e) => MarkListItem(e.Container);
        }
        foreach (var c in propertyList.GetRealizedContainers()) MarkListItem(c);
    }

    void MarkListItem(Control c)
    {
        if (c is not TemplatedControl item) return;
        if (item.DataContext is EntityPropertyInspector p && IsInheritedKey(p.name)) item.Foreground = Brushes.Gray;
        else item.ClearValue(TemplatedControl.ForegroundProperty);
    }

    /// <summary>Hook: after the value editor and help are built for the selected key.</summary>
    void ArchetypeDecorate(EntityPropertyInspector prop, List<string> values)
    {
        if (!HasArchetypes()) return;

        if (prop.name == ArchetypeData.Key)
        {
            if (entityRefs.Select(e => e.EntityName).Distinct().Count() == 1)
                propertyEditorHost.Content = ArchetypePicker(prop, values);
            return;
        }

        var rows = entityRefs.Select(e =>
        {
            string own = OwnValue(e, prop.name), value = null, from = null;
            bool has = ArchetypeData.For(e)?.TryGet(prop.name, out value, out from) == true;
            return (own, has, value, from);
        }).ToList();
        if (!rows.Any(r => r.has)) return;

        var source = rows.First(r => r.has);
        var shown = rows.Select(r => string.IsNullOrWhiteSpace(r.own) && r.has ? r.value : r.own ?? string.Empty).ToList();
        Control editor = BuildEditorFor(prop, shown);

        var reset = new Button { Content = "Reset", FontSize = 11, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(reset, $"Blank it: inherit {source.from}'s value");
        reset.Click += (_, _) =>
        {
            CommitPropertyValue(prop, string.Empty);
            RefreshPropertySelection();
        };
        DockPanel.SetDock(reset, Dock.Right);

        void Show()
        {
            bool inherited = IsInheritedKey(prop.name);
            editor.Opacity = inherited ? InheritedOpacity : 1;
            reset.IsEnabled = entityRefs.Any(e => !string.IsNullOrWhiteSpace(OwnValue(e, prop.name)));
            hintText.Text = (prop.hint ?? "") + "\n\n" + (inherited
                ? $"Inherited from {source.from}: {source.value}. Set a value to override it."
                : $"Archetype {source.from} gives {source.value}. Reset to inherit it.");
            foreach (var c in propertyList.GetRealizedContainers()) MarkListItem(c);
        }
        // A change goes through upstream's commit first; read the result after it.
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty || e.Property == NumericUpDown.ValueProperty
                || e.Property == SelectingItemsControl.SelectedItemProperty || e.Property == ToggleButton.IsCheckedProperty)
                Dispatcher.UIThread.Post(Show);
        };

        var panel = new DockPanel { LastChildFill = true };
        panel.Children.Add(reset);
        panel.Children.Add(editor);
        propertyEditorHost.Content = panel;
        Show();
    }

    /// <summary>The "Archetype" key: the class's presets, blank meaning its base preset.</summary>
    Control ArchetypePicker(EntityPropertyInspector prop, List<string> values)
    {
        string cls = entityRefs[0].EntityName;
        string baseName = ArchetypeData.BaseOf(cls);
        var presets = ArchetypeData.ForClass(cls).ToList();

        var items = new List<ComboBoxItem> { new() { Content = $"(blank: {baseName})", Tag = "" } };
        foreach (var p in presets)
            items.Add(new ComboBoxItem { Content = p.Base != null ? $"{p.Name}  < {p.Base}" : p.Name, Tag = p.Name });

        bool allSame = values.Distinct().Count() == 1;
        string current = allSame ? (values.FirstOrDefault() ?? "").Trim() : null;
        if (current != null && current != "" && !items.Any(i => (string)i.Tag == current))
            items.Add(new ComboBoxItem { Content = $"{current} (no such preset: {baseName} is used)", Tag = current });

        var combo = new ComboBox { ItemsSource = items, HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.SelectedItem = current == null ? null : items.First(i => (string)i.Tag == current);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not ComboBoxItem item) return;
            CommitPropertyValue(prop, (string)item.Tag);
            Dispatcher.UIThread.Post(ArchetypeMarkList);
        };

        hintText.Text = (prop.hint ?? "") + "\n\nPresets for " + cls + ": " + string.Join(", ", presets.Select(p => p.Name))
            + (presets.FirstOrDefault()?.File is string f ? $" (Working/Archetypes/{f})" : "")
            + ". Blank keys take the preset's value, shown grey.";
        return combo;
    }
}
