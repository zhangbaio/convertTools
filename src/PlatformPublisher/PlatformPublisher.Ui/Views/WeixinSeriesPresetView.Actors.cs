using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using PlatformPublisher.Weixin.Publishing;
using static PlatformPublisher.Weixin.Publishing.WeixinSeriesFields;

namespace PlatformPublisher.Desktop.Views;

public partial class WeixinSeriesPresetView
{
    private Control CreateActorEditor(WeixinSeriesFormPreview preview, WeixinSeriesFormValue actors,
        IReadOnlyDictionary<string, string> overrides)
    {
        var rows = new List<(Control Panel, Func<WeixinSeriesActorRow> Read)>();
        var list = new StackPanel { Spacing = 8 };
        var section = new StackPanel { Spacing = 8 };
        var photoValue = preview.Fields.First(field => field.Key == ActorPhotos).Value;
        var photos = ReadLines(photoValue);
        var initial = ReadLines(actors.Value).Select(line => line.Split('|', 3, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 3).Select((parts, index) =>
                new WeixinSeriesActorRow(parts[0], parts[1], parts[2], photos.ElementAtOrDefault(index) ?? "")).ToList();
        var hasOverrides = overrides.ContainsKey(ActorRows);
        var discardLegacy = false;
        if (hasOverrides)
            initial = JsonSerializer.Deserialize<List<WeixinSeriesActorRow>>(overrides[ActorRows]) ?? [];

        var status = new TextBlock
        {
            Classes = { "pageSummary" }, TextWrapping = TextWrapping.Wrap,
            Text = actors.Status == WeixinSeriesFieldStatus.Required ? "需补齐演员资料和对应照片" : actors.Source,
        };
        section.Children.Add(new TextBlock { Text = "演员资料与照片", Classes = { "configurationLabel" } });
        section.Children.Add(status);
        section.Children.Add(list);

        var empty = new WeixinSeriesActorRow("", "", "", "");
        foreach (var actor in initial) AddRow(actor);
        while (rows.Count < 2) AddRow(empty);

        var add = new Button { Content = "添加演员" };
        add.Click += (_, _) => { MarkEdited(); AddRow(empty); };
        var inherit = new Button { Content = "跟随项目" };
        inherit.Click += (_, _) =>
        {
            hasOverrides = false;
            discardLegacy = true;
            list.Children.Clear();
            rows.Clear();
            AddRow(empty);
            AddRow(empty);
            status.Text = "将使用继承的演员资料";
        };
        section.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, inherit } });

        _projectEditors[ActorRows] = () => hasOverrides ? JsonSerializer.Serialize(rows.Select(row => row.Read())
            .Where(actor => actor.Name.Length + actor.Role.Length + actor.Profile.Length + actor.Photo.Length > 0)) : "";
        _projectEditors[Actors] = () => hasOverrides || discardLegacy ? "" : overrides.GetValueOrDefault(Actors) ?? "";
        _projectEditors[ActorPhotos] = () => hasOverrides || discardLegacy ? "" : overrides.GetValueOrDefault(ActorPhotos) ?? "";
        return section;

        void MarkEdited()
        {
            hasOverrides = true;
            status.Text = "本项目覆盖";
        }

        void AddRow(WeixinSeriesActorRow actor)
        {
            var name = Input("演员姓名", actor.Name);
            var role = Input("角色", actor.Role);
            var profile = Input("演员简介", actor.Profile);
            var photo = Input("演员照片", actor.Photo);
            var browse = new Button { Content = "选择照片" };
            var remove = new Button { Content = "移除演员" };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
                ColumnSpacing = 8, RowSpacing = 5,
            };
            Add(name, 0, 0);
            Add(role, 0, 1);
            Add(remove, 0, 3);
            Add(profile, 1, 0, 4);
            Add(photo, 2, 0, 3);
            Add(browse, 2, 3);
            var panel = new Border { Child = grid, Padding = new Thickness(8), BorderThickness = new Thickness(1),
                BorderBrush = Brush.Parse("#D8E1EC"), CornerRadius = new CornerRadius(6) };
            rows.Add((panel, () => new WeixinSeriesActorRow(Read(name), Read(role), Read(profile), Read(photo))));
            list.Children.Add(panel);
            remove.Click += (_, _) =>
            {
                MarkEdited();
                rows.RemoveAll(row => ReferenceEquals(row.Panel, panel));
                list.Children.Remove(panel);
            };
            browse.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择该演员的照片", FileTypeFilter = [FilePickerFileTypes.ImageAll],
                });
                if (files.Count > 0 && TopLevel.GetTopLevel(panel) is not null)
                    photo.Text = files[0].Path.LocalPath;
            };

            void Add(Control control, int row, int column, int span = 1)
            {
                Grid.SetRow(control, row);
                Grid.SetColumn(control, column);
                Grid.SetColumnSpan(control, span);
                grid.Children.Add(control);
            }
        }

        TextBox Input(string label, string value)
        {
            var input = new TextBox { Classes = { "configurationInput" }, Watermark = label, Text = value };
            AutomationProperties.SetName(input, label);
            // Listen to user input only. Initializing or replacing a row should retain inheritance.
            input.TextChanged += (_, _) =>
            {
                if (!string.Equals(Read(input), value, StringComparison.Ordinal) || hasOverrides)
                    MarkEdited();
            };
            return input;
        }
    }

    private static string Read(TextBox input) => input.Text?.Trim() ?? "";

    private static string[] ReadLines(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
