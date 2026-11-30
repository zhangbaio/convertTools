using Avalonia.Controls;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public sealed class AiModelPresetForm
{
    private readonly bool _image;
    private readonly TextBox _resolution;
    private readonly TextBox _ratio;

    public AiModelPresetForm(PlatformAiModelPreset preset, bool image, bool readOnly, bool create)
    {
        _image = image;
        Name = Input(create ? "" : preset.Name, readOnly);
        Endpoint = Input(preset.Endpoint, readOnly);
        Model = Input(preset.Model, readOnly);
        Timeout = new NumericUpDown
        {
            Minimum = 5, Maximum = 600, Increment = 5, Value = Math.Clamp(preset.Timeout, 5, 600),
            IsEnabled = !readOnly, Classes = { "configurationInput" },
        };
        _resolution = Input(preset.Quality, readOnly);
        _ratio = Input(PosterImageConfigHelper.NormalizeDoubaoImageRatio(preset.Size), readOnly);
    }

    public TextBox Name { get; }
    public TextBox Endpoint { get; }
    public TextBox Model { get; }
    public NumericUpDown Timeout { get; }

    public void AddTo(AccountAiEditor.DetailWindow window)
    {
        window.Add("预设名称", Name);
        window.Add("接口地址", Endpoint);
        window.Add(_image ? "模型 ID" : "模型名称", Model);
        if (_image)
        {
            window.Add("分辨率", _resolution);
            window.Add("比例", _ratio);
        }
        else
        {
            window.Add("请求超时（秒）", Timeout);
        }
    }

    public string? Validate()
    {
        if (Read(Name).Length == 0 || Read(Model).Length == 0 || PlatformAiServiceKey.OriginOf(Read(Endpoint)) is null)
            return "请填写预设名称、有效的 HTTP(S) 接口地址和模型。";
        if (_image && (Read(_resolution).Length == 0 ||
            PosterImageConfigHelper.NormalizeDoubaoImageRatio(Read(_ratio)) != Read(_ratio)))
            return "请填写分辨率和有效的图片比例，例如 3:4、9:16、1:1 或 auto。";
        return null;
    }

    public PlatformAiModelPreset Build(PlatformAiModelPreset original, string id) =>
        original with
        {
            Id = id, Name = Read(Name), Endpoint = Read(Endpoint), Model = Read(Model),
            Timeout = (int)(Timeout.Value ?? original.Timeout),
            Provider = "doubao", Size = Read(_ratio), Quality = Read(_resolution),
        };

    private static TextBox Input(string text, bool readOnly) => new()
    {
        Text = text, IsReadOnly = readOnly, Classes = { "configurationInput" },
    };

    private static string Read(TextBox input) => input.Text?.Trim() ?? "";
}