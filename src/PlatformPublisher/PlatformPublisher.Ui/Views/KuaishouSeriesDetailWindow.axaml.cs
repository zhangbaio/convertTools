using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PlatformPublisher.Kuaishou.Publishing;
using Service = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeriesService;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouSeriesDetailWindow : Window
{
    private readonly CancellationTokenSource _life;
    private readonly CancellationToken _ct;
    private readonly Service _service;
    private readonly bool _canWrite;
    private readonly Func<Uri, bool, CancellationToken, Task<Bitmap>> _loadImage;
    private Task<KuaishouApiSession>? _session;
    private KuaishouSeriesInfo? _info;
    private KuaishouAuditInfo? _audit;
    private KuaishouEpisodeList? _episodes;
    private bool _verified;
    internal KuaishouOnlineSeries Series { get; private set; }
    internal KuaishouOnlineEpisode? Selection { get; private set; }

    public KuaishouSeriesDetailWindow(Service service, KuaishouOnlineSeries series, bool canWrite,
        Func<Uri, bool, CancellationToken, Task<Bitmap>> loadImage, CancellationToken token)
    {
        _service = service;
        _canWrite = canWrite;
        _loadImage = loadImage;
        Series = series;
        _life = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ct = _life.Token;
        InitializeComponent();
        Account.Text = "查询账号  " + service.Account;
        SeriesId.Text = $"ID  {series.Id}";
        Shelf.Click += (_, _) => Close("shelf");
        Repair.Click += (_, _) => Close("repair");
        Video.Click += (_, _) => Close("video");
        RetryInfo.Click += async (_, _) => await RefreshInfoAsync();
        RetryAudit.Click += async (_, _) => await RefreshAuditAsync(true);
        RetryEpisodes.Click += async (_, _) => await RefreshEpisodesAsync();
        ToggleInfo.Click += (_, _) =>
        {
            InfoPanel.IsVisible = !InfoPanel.IsVisible;
            ToggleInfo.Content = InfoPanel.IsVisible ? "收起" : "展开";
        };
        PosterButton.Click += async (_, _) => await PreviewAsync();
        SizeChanged += (_, e) =>
        {
            InfoScroll.MaxHeight = Math.Clamp(e.NewSize.Height * 0.44, 175, 440);
            Facts.Columns = e.NewSize.Width < 940 ? 2 : 4;
        };
        SetupTable();
        RenderHeader();
        ShowProblems(series.Reason, series.UploadFailure, series.Disposal);
        RenderInfo();
        Opened += async (_, _) =>
        {
            await Task.WhenAll(RefreshInfoAsync(), RefreshEpisodesAsync());
        };
        Closed += (_, _) =>
        {
            _life.Cancel();
            _life.Dispose();
            if (_session != null) _ = DisposeSessionAsync(_session);
            foreach (var task in _images.Values) _ = ReleaseImageAsync(task);
        };
    }

    private Task<KuaishouApiSession> SessionAsync()
    {
        if (_session is null or { IsFaulted: true } or { IsCanceled: true })
            _session = _service.Shelf.OpenAsync(_ct);
        return _session;
    }

    private static async Task DisposeSessionAsync(Task<KuaishouApiSession> task)
    {
        try { (await task).Dispose(); }
        catch when (!task.IsCompletedSuccessfully) { }
    }

    private void RenderHeader()
    {
        SeriesName.Text = Series.Title;
        ToolTip.SetTip(SeriesName, Series.Title);
        Badges.Children.Clear();
        Badges.Children.Add(KuaishouOnlineSeriesView.Badge(Series.Sale));
        Badges.Children.Add(KuaishouOnlineSeriesView.Badge(Series.Audit));
        Shelf.Content = Series.Remembered == null ? "上架" : "查看跳过原因";
        Shelf.IsEnabled = _canWrite && _verified && (Series.CanShelf || Series.Remembered != null);
        Repair.IsEnabled = _canWrite && _verified && Series.Rejected && Series.Reason.Length > 0;
        Video.IsVisible = _canWrite && Series.Editable && Series.Rejected;
        Video.IsEnabled = _verified && Selection != null && Series.Reason.Length > 0;
    }

    private async Task RefreshInfoAsync()
    {
        RetryInfo.IsEnabled = false;
        RetryAudit.IsEnabled = false;
        InfoHint.Text = "正在读取详情…";
        _verified = false;
        RenderHeader();
        var errors = new List<string>();
        try
        {
            var session = await SessionAsync();
            try
            {
                var latest = await Service.ReadCurrentAsync(session, Series.Id, _ct);
                _ct.ThrowIfCancellationRequested();
                Series = latest;
                _verified = true;
                _audit = null;
                ShowProblems(Series.Rejected ? Series.DisplayReason : Series.Reason, Series.UploadFailure, Series.Disposal);
                RenderHeader();
                RenderInfo();
                RenderEpisodes();
            }
            catch (Exception ex) when (!_ct.IsCancellationRequested) { errors.Add(ex.Message); }
            var audit = RefreshAuditAsync();
            try
            {
                _info = await Service.ReadInfoAsync(session, Series.Id, _ct);
                _ct.ThrowIfCancellationRequested();
                RenderInfo();
            }
            catch (Exception ex) when (!_ct.IsCancellationRequested) { errors.Add(ex.Message); }
            await audit;
        }
        catch (Exception ex) { if (!_ct.IsCancellationRequested) errors.Add(ex.Message); }
        finally
        {
            InfoHint.Text = string.Join(" · ", errors);
            RetryInfo.Content = errors.Count == 0 ? "刷新详情" : "重试详情";
            RetryInfo.IsEnabled = true;
            RetryAudit.IsEnabled = true;
        }
    }

    private async Task RefreshAuditAsync(bool standalone = false)
    {
        RetryAudit.IsEnabled = RetryInfo.IsEnabled = false;
        RetryAudit.IsVisible = false;
        try
        {
            var audit = await Service.ReadAuditInfoAsync(await SessionAsync(), Series, _ct);
            _ct.ThrowIfCancellationRequested();
            _audit = audit;
            Series = audit.Series;
            ShowProblems(audit.Review, audit.Upload, audit.Disposal);
            RenderEpisodes();
        }
        catch (Exception ex)
        {
            if (_ct.IsCancellationRequested) return;
            RetryAudit.IsVisible = true;
            ShowProblems(Series.Reason + "  审核信息加载失败 · " + ex.Message, Series.UploadFailure, Series.Disposal);
        }
        finally
        {
            RetryAudit.IsEnabled = true;
            if (standalone) RetryInfo.IsEnabled = true;
            RenderHeader();
        }
    }

    private static string Value(string? text) => string.IsNullOrWhiteSpace(text) ? "—" : text;

    private void ShowProblems(string review, string upload, string disposal)
    {
        Problems.IsVisible = review.Length + upload.Length + disposal.Length > 0;
        Review.Text = Value(review);
        UploadError.Text = Value(upload);
        Disposition.Text = Value(disposal);
    }

    private void RenderInfo()
    {
        var info = _info;
        var total = info?.Total > 0 ? info.Total : _episodes?.Rows.Length;
        string uploaded = _episodes == null || _episodes.Rows.Any(x => x.Uploaded == "—") ? "—"
            : _episodes.Rows.Count(x => x.Uploaded == "是").ToString();
        Facts.Children.Clear();
        void Fact(string label, string? text)
        {
            Facts.Children.Add(new StackPanel
            {
                Margin = new(0,0,10,8), Spacing = 3,
                Children =
                {
                    new TextBlock { Classes = { "note" }, Text = label },
                    new SelectableTextBlock { Text = Value(text), FontSize = 14, TextWrapping = TextWrapping.Wrap }
                }
            });
        }
        Fact("上传集数 / 总集数", $"{uploaded} / {total?.ToString() ?? "—"}");
        Fact("内容类型", info?.Category is { Length: > 0 } type ? type : Series.Category);
        Fact("短剧分类", info?.Tags);
        Fact("售卖方式", info?.Revenue);
        Fact("营销方式", info?.Promotion);
        Fact("全剧价格", info?.Price);
        Fact("是否完结", info?.Finished);
        Fact("作者昵称", Series.Author.Length == 0 && Series.AuthorId.Length > 0 && Series.AuthorId == _service.Scope.UserId
            ? _service.Account : Series.Author);
        Fact("作者 UID", Series.AuthorId);
        Fact("合作截止时间", info?.Deadline);
        Fact("创建时间", info?.Created is { Length: > 0 } date ? date : Series.Created);
        Fact("修改时间", info?.Updated);
        Description.Text = info?.Description;
        Description.IsVisible = !string.IsNullOrWhiteSpace(Description.Text);
        LoadImage(Poster, Series.Cover);
    }
}
