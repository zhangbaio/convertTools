using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Publishing;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Iqiyi.Publishing;
using PlatformPublisher.Weixin.Publishing;
using PlatformPublisher.Desktop.ViewModels;
using ShortDrama.Infrastructure.Automation;
using ShortDrama.Infrastructure.DependencyInjection;
using ShortDrama.Core.Interfaces;
using ShortDrama.Infrastructure.Rendering;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Services.VideoDedup;
using OverLimitEpisodePolicy = TikTokPublisher.Core.Services.OverLimitEpisodePolicy;
using TikTokPublisher.Ui.ViewModels;
using PlatformPublisher.Adx.Automation;
using PlatformPublisher.Adx.Security;
using PlatformPublisher.Adx.Storage;
using PlatformPublisher.Analytics.Services;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Kuaishou.Analytics;
using PlatformPublisher.Weixin.Analytics;
using PlatformPublisher.Persistence;
using PlatformPublisher.Materials;
using PlatformPublisher.Publishing.Execution;
using PlatformPublisher.Publishing.Storage;

namespace PlatformPublisher.Desktop.Services;

internal static class PlatformPublisherServices
{
    internal static ServiceProvider Build(bool embeddedInTikTok = false, IServiceProvider? embeddedKuaishou = null)
    {
        var jobScope = embeddedKuaishou is not null ? PublishJobScope.Weixin
            : embeddedInTikTok ? PublishJobScope.Kuaishou : PublishJobScope.All;
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information));
        services.AddShortDramaServices();
        // 默认下载器是旧红果 hgm.php，不认识 hghigh: 书号。共享流水线改用和 TikTok 助手相同的多链路下载器。
        services.AddSingleton<HongguoNewApiService>();
        services.AddSingleton<HongguoHighApiService>();
        services.AddSingleton<HongguoMemoryReaderService>();
        services.AddSingleton<HongguoDramaSearchService>();
        services.AddSingleton<HongguoDramaDownloader>();
        // 快手沿用本土剧链路，和 TikTok 当前账号的海外链路隔离。嵌入助手时读系统设置里选中的本土链路。
        services.AddSingleton(YunfanClientSettingsRepository.Shared);
        services.AddSingleton(_ => embeddedInTikTok
            ? new YunfanDramaSettingsProvider(new TikTokPublisher.Core.Services.TikTokClientSettingsRepository(), pinDomesticChain: true)
            : new YunfanDramaSettingsProvider(YunfanClientSettingsRepository.Shared));
        services.AddSingleton<IDramaSettingsProvider>(provider => provider.GetRequiredService<YunfanDramaSettingsProvider>());
        services.AddSingleton<DramaSourceRouter>();
        services.AddSingleton<IDramaSearchService>(provider => provider.GetRequiredService<DramaSourceRouter>());
        services.AddSingleton<IDramaDownloader>(provider => provider.GetRequiredService<DramaSourceRouter>());
        services.AddSingleton<IDocumentRenderService, LibreOfficeDocumentRenderService>();
        services.AddSingleton(_ =>
        {
            var database = embeddedKuaishou?.GetRequiredService<PlatformDatabase>()
                ?? new PlatformDatabase(PlatformPublisherPaths.MainDatabasePath);
            PlatformDatabaseInitializer.EnsureMainDatabase(database);
            return database;
        });
        services.AddSingleton<IJsonSettingStore, JsonSettingStore>();
        services.AddSingleton<IqiyiWorkspaceStore>();
        services.AddSingleton<IqiyiProjectImporter>();
        services.AddSingleton<IqiyiPackageExporter>();
        services.AddSingleton<IIqiyiAiCatalog, IqiyiSharedAiCatalog>();
        services.AddSingleton<IIqiyiAiGenerator, IqiyiAiService>();
        services.AddSingleton<IqiyiQueue>();
        services.AddSingleton<IqiyiWorkspaceViewModel>();
        services.AddSingleton<ISecureBlobStore, SecureBlobStore>();
        if (OperatingSystem.IsMacOS())
            services.AddSingleton<IDataProtector, MacKeychainDataProtector>();
        else
            services.AddSingleton<IDataProtector, WindowsDataProtector>();
        services.AddSingleton<KuaishouCredentialStore>();
        services.AddSingleton<KuaishouAccountAiStore>();
        services.AddSingleton<WeixinSeriesAiSettings>();
        services.AddSingleton<AccountJsonSettingStore>();
        services.AddSingleton<DatabaseBackupService>();
        services.AddSingleton<LegacyDatabaseImporter>();
        services.AddSingleton<PublishItemEventStore>();
        services.AddSingleton<ProjectStateDocumentStore>();
        services.AddSingleton(provider => embeddedKuaishou?.GetRequiredService<PublishJobStore>()
            ?? new PublishJobStore(provider.GetRequiredService<PlatformDatabase>()));
        services.AddSingleton<PublishAccountStore>();
        services.AddSingleton(provider => embeddedKuaishou?.GetRequiredService<ChannelsPublisher.Core.Services.AccountStore>()
            ?? new ChannelsPublisher.Core.Services.AccountStore(
                provider.GetRequiredService<PlatformDatabase>(), ChannelsPublisher.Core.Services.AppPaths.AccountsFile));
        services.AddSingleton(_ => new AnalyticsRepository(PlatformPublisherPaths.MainDatabasePath));
        services.AddSingleton<AnalyticsQueryService>();
        services.AddSingleton<LocalPublishActivitySyncService>();
        services.AddSingleton<IAnalyticsActivitySink, AnalyticsActivitySink>();
        services.AddSingleton<AnalyticsCollectionCoordinator>();
        services.AddSingleton<YunfanAnalyticsImporter>();
        services.AddSingleton<WeixinAnalyticsCollector>();
        services.AddSingleton<KuaishouAnalyticsCollector>();
        services.AddSingleton<KuaishouWorksPlayCollector>();
        services.AddSingleton<KuaishouMonthlyBillClient>();
        services.AddSingleton(provider => new WeixinWorkflowSettingsStore(
            provider.GetRequiredService<IJsonSettingStore>(), jobScope == PublishJobScope.Kuaishou));
        services.AddSingleton<LegacyAccountSessionImportService>();
        services.AddSingleton<WeixinDirectoryMaterialPublishService>();
        services.AddSingleton<WeixinMaterialDownloadService>();
        services.AddSingleton<WeixinHighlightScheduleService>();
        services.AddSingleton<ShortDrama.Desktop.Services.WeixinMaterialChannelVideoDeleteService>();
        services.AddSingleton<WeixinSystemHighlightPublishService>();
        services.AddSingleton<WeixinLocalVideoPublishService>();
        services.AddSingleton<WeixinAdxMaterialPublishService>();
        if (OperatingSystem.IsMacOS())
            services.AddSingleton<IAdxDataProtector, AdxDataProtectorAdapter>();
        else
            services.AddSingleton<IAdxDataProtector, WindowsAdxDataProtector>();
        services.AddSingleton(provider => new AdxSettingsStore(
            provider.GetRequiredService<IJsonSettingStore>(),
            Path.Combine(PlatformPublisherPaths.DataRoot, "adx", "settings.json")));
        services.AddSingleton(provider => new AdxCredentialStore(
            Path.Combine(PlatformPublisherPaths.DataRoot, "adx", "password.dat"),
            provider.GetRequiredService<IAdxDataProtector>(),
            provider.GetRequiredService<ISecureBlobStore>()));
        services.AddSingleton(provider => new AdxSessionStore(
            Path.Combine(PlatformPublisherPaths.DataRoot, "adx", "auth-state.dat"),
            provider.GetRequiredService<IAdxDataProtector>(),
            provider.GetRequiredService<ISecureBlobStore>()));
        services.AddSingleton<AdxBatchStore>();
        services.AddSingleton<AdxAutomationService>();
        services.AddSingleton<IMaterialSourceResolver, ProjectMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, LocalDirectoryMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, DirectoryGroupMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, CustomFileMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, AdxMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, SystemHighlightMaterialResolver>();
        services.AddSingleton<IMaterialSourceResolver, DownloadedWorkMaterialResolver>();
        services.AddSingleton<MaterialResolverRegistry>();
        services.AddSingleton<MaterialDraftFactory>();
        services.AddSingleton<UnifiedPublishRepository>();
        services.AddSingleton<LegacyPublishDraftMigrator>();
        services.AddSingleton<DramaTitleImportService>();
        services.AddSingleton<IPublishBatchStore>(provider=>provider.GetRequiredService<UnifiedPublishRepository>());
        services.AddSingleton<AccountOperationGate>();
        services.AddSingleton<IUnifiedMaterialExecutor, WeixinUnifiedMaterialExecutor>();
        services.AddSingleton<PublishBatchCoordinator>();
        services.AddSingleton<WeixinAutoShelfService>();
        services.AddSingleton<WeixinSmartRecutService>();
        services.AddSingleton<WeixinManagementSyncService>();
        services.AddSingleton<WeixinProofArtifactsService>();
        services.AddSingleton<WeixinStoryboardRecordingService>();
        services.AddSingleton<WeixinSeriesConfigOverrideService>();
        services.AddSingleton<WeixinSeriesApiUploadService>();
        if (jobScope == PublishJobScope.Weixin)
        {
            services.AddSingleton<WeixinSeriesPresetStore>();
            services.AddSingleton<WeixinSeriesFormService>();
        }
        services.AddSingleton<IAiRuntimeSettingsProvider, PlatformAiRuntimeSettingsProvider>();
        services.AddSingleton<IPlatformPublishAdapter, WeixinChannelPublishAdapter>();
        services.AddSingleton<KuaishouPersonalSessionService>();
        services.AddSingleton<KuaishouAdxBatchResolver>();
        services.AddSingleton<KuaishouPersonalAdxPublishService>();
        services.AddSingleton(provider => new KuaishouPersonalProjectDataService(
            provider.GetRequiredService<IProjectScanner>(),
            provider.GetRequiredService<KuaishouPersonalUploadStateStore>(),
            count =>
            {
                var (minimum, maximum) = OverLimitEpisodePolicy.ResolveEpisodeBounds();
                return UploadTitleImportService.ResolveEpisodeLimitError(count, minimum, maximum);
            },
            VideoProcessingConcurrency.RunWithSlotAsync));
        services.AddSingleton<KuaishouPersonalPreparationService>();
        services.AddSingleton<Func<string, KuaishouPublishInfoAiSettings>>(provider => accountId =>
        {
            var settings = KuaishouAccountAiSettings.Load(accountId, provider.GetRequiredService<KuaishouAccountAiStore>());
            return new KuaishouPublishInfoAiSettings(settings.AiTextEndpoint, settings.AiTextApiKey,
                settings.AiTextModel, settings.AiTextTimeoutSeconds, "");
        });
        services.AddSingleton<KuaishouPersonalFirstPageService>();
        services.AddSingleton<KuaishouPersonalEpisodeUploadService>();
        services.AddSingleton<KuaishouPersonalUploadStateStore>();
        if (OperatingSystem.IsMacOS())
            services.AddSingleton(_ => new KuaishouCommitmentService(async (source, directory, ct) =>
            {
                var output = Path.Combine(directory, Path.GetFileNameWithoutExtension(source) + ".pdf");
                return (await new TikTokPublisher.Core.Services.TikTokProofMaterialPdfRenderService()
                    .RenderAsync(source, output, new() { AllowLibreOfficeFallback = true }, cancellationToken: ct)).PdfPath;
            }));
        else
            services.AddSingleton(provider => new KuaishouCommitmentService(provider.GetRequiredService<IDocumentRenderService>()));
        services.AddSingleton<KuaishouOnlineQueueStore>();
        services.AddSingleton<KuaishouOnlineQueueProcessor>();
        services.AddSingleton<IKuaishouAccountEditionCatalog>(provider =>
            new GlobalKuaishouAccountEditionCatalog(
                provider.GetRequiredService<ChannelsPublisher.Core.Services.AccountStore>(),
                excludeRemovedWorkspaceAccounts: embeddedInTikTok));
        services.AddSingleton<KuaishouOnlineQueueWorker>();
        services.AddSingleton<KuaishouScheduledShelfService>();
        services.AddSingleton<KuaishouPersonalUploadService>();
        services.AddSingleton<IPlatformPublishAdapter, KuaishouPersonalPublishAdapter>();
        services.AddSingleton<IPlatformPublishAdapter, KuaishouEnterprisePublishAdapter>();
        services.AddSingleton<PlatformPublishCoordinator>();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<MainWindowViewModel>(provider, jobScope));
        services.AddSingleton<AnalyticsViewModel>();
        services.AddSingleton<UnifiedPublishViewModel>();
        services.AddSingleton(provider => new SystemSettingsViewModel(kuaishouPublishPrompts: true,
            settingsRepository: provider.GetRequiredService<YunfanClientSettingsRepository>())
        {
            LoginSettingsHint = "短剧搜索、下载和数据链路参数为多平台助手独立配置；平台登录信息请在左侧全局账号的账号设置中维护。",
        });
        return services.BuildServiceProvider();
    }
}
