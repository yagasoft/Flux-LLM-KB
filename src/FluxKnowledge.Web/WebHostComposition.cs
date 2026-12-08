using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Models;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Application.Visibility;
using FluxKnowledge.Application.Search;
using FluxKnowledge.Application.Knowledge;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.IntegrationV1.Code;
using FluxKnowledge.Application.IntegrationV1.Corpus;
using FluxKnowledge.Application.IntegrationV1.Operations;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.Inference.Models;
using FluxKnowledge.Infrastructure.Inference.Search;
using FluxKnowledge.Infrastructure.SqlServer;
using FluxKnowledge.Infrastructure.SqlServer.Configuration;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using FluxKnowledge.Infrastructure.SqlServer.Visibility;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Infrastructure.Usearch;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Integrations.Windows;
using FluxKnowledge.Integrations.Documents;
using FluxKnowledge.Integrations.Models;
using FluxKnowledge.Integrations.Media;
using FluxKnowledge.Integrations.Outlook;
using FluxKnowledge.Web.Components.Status;
using FluxKnowledge.Web.Components.Sources;
using FluxKnowledge.Web.Components.Outlook;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using FluxKnowledge.Web.Components.OperatorActions;
using FluxKnowledge.Web.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;

namespace FluxKnowledge.Web;

public static class WebHostComposition
{
    private static LiveRootLayout? _isolatedTestLayout;

    public static IServiceCollection AddFluxKnowledgeServices(
        IServiceCollection services,
        IConfiguration configuration) =>
        AddFluxKnowledgeServicesCore(
            services,
            configuration,
            _isolatedTestLayout ?? LiveRootLayout.Production,
            strictProductionPaths: _isolatedTestLayout is null,
            productionStorageBindings: null);

    internal static IServiceCollection AddProductionFluxKnowledgeServicesForTests(
        IServiceCollection services,
        IConfiguration configuration) =>
        AddFluxKnowledgeServicesCore(
            services,
            configuration,
            LiveRootLayout.Production,
            strictProductionPaths: true,
            productionStorageBindings: null);

    internal static IServiceCollection AddProductionFluxKnowledgeServicesForTests(
        IServiceCollection services,
        IConfiguration configuration,
        ProductionStorageTestBindings productionStorageBindings) =>
        AddFluxKnowledgeServicesCore(
            services,
            configuration,
            LiveRootLayout.Production,
            strictProductionPaths: true,
            productionStorageBindings);

    internal static void ConfigureIsolatedTestLayout(LiveRootLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (layout.IsProduction)
        {
            throw new ArgumentException("The isolated Web test layout cannot be production.", nameof(layout));
        }

        Interlocked.CompareExchange(ref _isolatedTestLayout, layout, null);
    }

    internal static NativeGoLiveRuntimeConfiguration ReadNativeGoLiveRuntimeOptions(
        IConfiguration configuration) => NativeGoLiveRuntimeOptions.Read(configuration);

    internal static IConfigurationRoot LoadCanonicalProductionConfiguration(
        INoFollowPathOpener opener) =>
        NoFollowJsonConfigurationProvider.LoadCanonicalProduction(
            NoFollowJsonConfigurationProvider.CanonicalProductionPath,
            opener);

    internal static bool IsIsolatedTestComposition => _isolatedTestLayout is not null;

    internal static IServiceCollection AddStagingFluxKnowledgeServices(IServiceCollection services, StagingHostSettings settings)
    {
        var existingHostedServices = services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)).ToHashSet();
        AddFluxKnowledgeServicesCore(services, settings.Configuration, settings.Layout,
            strictProductionPaths: false, productionStorageBindings: null, stagingSql: settings.Sql);
        if (settings.JournalIisVolumes is { } volumes)
            services.Replace(ServiceDescriptor.Singleton<ISourceJournalVolumeInventory>(new StagingJournalVolumeInventory(volumes)));
        if (settings.DashboardReadBenchmark)
        {
            // Benchmark the real read path against stable rows. Core application services
            // include autonomous writers beyond Worker:Enabled; retain pre-existing host
            // infrastructure and leave ordinary staging/production composition unchanged.
            foreach (var descriptor in services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
                         !existingHostedServices.Contains(descriptor)).ToArray()) services.Remove(descriptor);
        }
        services.AddDataProtection().SetApplicationName("FluxKnowledge.Staging." + settings.CatalogName)
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(settings.Layout.ConfigRoot, "browser-data-protection")));
        services.AddSingleton(settings);
        // Dashboard projections need the SQL status reader, but no scheduler, executor,
        // owner probe or native worker is registered or started in functional staging.
        services.AddScoped<IGpuSchedulerStore>(provider => new SqlGpuSchedulerStore(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            timeProvider: provider.GetRequiredService<TimeProvider>(), sourceAdmission: provider.GetRequiredService<ISourceWorkAdmission>()));
        services.AddSingleton<FluxKnowledge.Application.Contracts.ISourceRootPathPolicy>(provider =>
            new StagingSourceRootPathPolicy(new SourceRootPathPolicy(
                new LocalIngressOptions([settings.SourcesRoot]),
                new SourceRootPathPolicyOptions(settings.Layout.AppOwnedLocations.Append(@"I:\FluxKnowledge").Append(@"J:\Models").ToArray())), settings.SourcesRoot));
        if (settings.IndexPublicationMode == "Segmented")
        {
            if (settings.CpuSemantic)
            {
                services.Replace(ServiceDescriptor.Singleton(provider => new UsearchSegmentCache(
                    provider.GetRequiredService<UsearchIndexOptions>(), provider.GetRequiredService<IIndexSegmentReadLeaseFactory>(),
                    provider.GetRequiredService<IIndexSegmentOwnerStore>(), provider.GetRequiredService<TimeProvider>(),
                    searchExpansion: settings.AnnSearchExpansion)));
                // Share immutable verified J: weights only. Ownership and all mutable state belong to this stage.
                services.AddSingleton(_ => BgeSearchRuntimeComposition.CreateModelStores());
                services.AddSingleton(provider => new ResidentCpuPassageInference(
                    ct => BgeCpuResidentModelFactory.LoadAsync(provider.GetRequiredService<BgeGpuModelStores>(),
                        async ownerToken => (IDisposable)await CpuSearchOwnerLease.AcquireAsync(settings.Layout.RuntimeRoot, ownerToken), ct,
                        settings.CpuRerankerShards, settings.CpuRerankerThreads),
                    new(BgeOfflineModels.EmbeddingFingerprint, 1024), BgeOfflineModels.RerankerFingerprint, maximumPendingRequests: 1));
                services.AddSingleton<IScheduledPassageInference>(provider => provider.GetRequiredService<ResidentCpuPassageInference>());
                services.AddSingleton<IHostedService, BgeCpuWarmupService>();
                // Sweep idle read views and close them while SQL is alive at shutdown.
                // No scope factory: this service must never start storage cleanup against copied work.
                services.AddSingleton<IHostedService>(provider => new UsearchSegmentCacheMaintenance(
                    provider.GetRequiredService<UsearchSegmentCache>(), provider.GetRequiredService<TimeProvider>(),
                    provider.GetRequiredService<ILogger<UsearchSegmentCacheMaintenance>>()));
                services.AddSingleton<IEmbeddingProvider, StagingCpuEmbeddingProvider>();
                services.AddSingleton(new CorpusRetrievalOptions(true));
                services.Replace(ServiceDescriptor.Scoped<ISearchService, PassageSearchService>());
                services.AddSingleton<BgePassageTokenizer>();
                services.AddSingleton(provider => new PassageBuilder(provider.GetRequiredService<BgePassageTokenizer>()));
            }
            else
            {
                services.AddSingleton(_ => new StagingPassageInference(new DeterministicTokenHashEmbeddingProvider()));
                services.AddSingleton<IScheduledPassageInference>(provider => provider.GetRequiredService<StagingPassageInference>());
                services.AddSingleton<IEmbeddingProvider>(provider => provider.GetRequiredService<StagingPassageInference>());
                services.AddSingleton(StagingPassageInference.CreatePassageBuilder());
            }
            services.AddScoped<IHybridPassageCandidateReader>(provider =>
                (IHybridPassageCandidateReader)provider.GetRequiredService<ICorpusRetrievalReader>());
            services.AddScoped<IHybridPassageRetrieval>(provider => new HybridPassageRetrievalEngine(
                provider.GetRequiredService<ICorpusRetrievalReader>(), provider.GetRequiredService<IHybridPassageCandidateReader>(),
                provider.GetRequiredService<ICorpusGenerationLeaseStore>(), provider.GetRequiredService<ICorpusAnnLeaseFactory>(),
                provider.GetRequiredService<IScheduledPassageInference>(), provider.GetRequiredService<IGpuInteractiveOwnerProbe>(),
                provider.GetRequiredService<ICorpusEvidenceCodec>(), provider.GetRequiredService<ILocalPrivateContentDisclosure>(),
                provider.GetRequiredService<TimeProvider>(), TimeSpan.FromSeconds(25),
                provider.GetService<ICorpusAnnPreparationSignal>()));
            // Synthetic segmented staging also needs a prepared projection, without model allocation.
            CorpusAnnPreparationService.Add(services);
            if (!settings.DashboardReadBenchmark) TextChunkWindowBackfillService.Add(services);
        }
        return services;
    }

    /// <summary>
    /// Runs before the published Web host is built. It permits only the provisioned source-worker,
    /// Outlook-capture, and explicit fixed local OCR hosted services.
    /// It starts no listener.
    /// </summary>
    internal static void ValidateNativeGoLiveComposition(
        IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var runtime = ReadNativeGoLiveRuntimeOptions(configuration);
        NativeGoLiveRuntimeOptions.ValidateEffective(runtime);
        var allowedHostedServiceTypes = new HashSet<Type>();
        allowedHostedServiceTypes.Add(typeof(OutboxPumpService));
        allowedHostedServiceTypes.Add(typeof(RetainedProcessorActivationHostedService));
        allowedHostedServiceTypes.Add(typeof(DerivedIndexRecoveryService));
        if (bool.TryParse(configuration["Search:HybridPassagesEnabled"], out var hybridEnabled) && hybridEnabled)
        {
            allowedHostedServiceTypes.Add(typeof(BgeCpuWarmupService));
            allowedHostedServiceTypes.Add(typeof(CorpusAnnPreparationService));
            allowedHostedServiceTypes.Add(typeof(TextChunkWindowBackfillService));
            allowedHostedServiceTypes.Add(typeof(GpuModelResidencyRuntime));
        }
        if (runtime.WorkerEnabled)
        {
            allowedHostedServiceTypes.Add(typeof(SourceWorkRecoveryService));
            allowedHostedServiceTypes.Add(typeof(SourceReconciliationService));
            allowedHostedServiceTypes.Add(typeof(LocalSourceRootWatchHostedService));
            allowedHostedServiceTypes.Add(typeof(CodeDisclosureProofRecoveryService));
            if (configuration.GetValue<bool>("SourceJournal:Enabled"))
                allowedHostedServiceTypes.Add(typeof(SourceChangeJournalService));
        }
        if (runtime.OutlookEnabled)
        {
            allowedHostedServiceTypes.Add(typeof(OutlookCaptureRecoveryService));
            allowedHostedServiceTypes.Add(typeof(OutlookWatchedExportPublisher));
        }
        if (runtime.LocalOcrEnabled)
        {
            allowedHostedServiceTypes.Add(typeof(PaddleOcrVlmCapacityBootstrapService));
            allowedHostedServiceTypes.Add(typeof(GpuSchedulerService));
            allowedHostedServiceTypes.Add(typeof(GpuExecutorDispatchRecoveryService));
            allowedHostedServiceTypes.Add(typeof(PaddleOcrVlmCompletionRecoveryService));
        }
        if (MediaTranscriptionComposition.ReadOptions(configuration).SourceRootIds.Count > 0)
            allowedHostedServiceTypes.Add(typeof(MediaTranscriptionDiscoveryService));
        var hostedServiceTypes = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Select(HostedServiceType)
            .ToArray();
        if (hostedServiceTypes.Length != allowedHostedServiceTypes.Count ||
            hostedServiceTypes.Any(type => type is null || !allowedHostedServiceTypes.Remove(type)))
            throw new InvalidOperationException("native-go-live-hosted-service-registered");
        var prohibited = runtime.LocalOcrEnabled
            ? []
            : new[] { typeof(GpuSchedulerService) };
        if (services.Any(descriptor => prohibited.Contains(descriptor.ServiceType) ||
                                       descriptor.ImplementationType is not null && prohibited.Contains(descriptor.ImplementationType)))
            throw new InvalidOperationException("native-go-live-prohibited-service-registered");
    }

    private static IServiceCollection AddFluxKnowledgeServicesCore(
        IServiceCollection services,
        IConfiguration configuration,
        LiveRootLayout liveRoot,
        bool strictProductionPaths,
        ProductionStorageTestBindings? productionStorageBindings,
        StagingSqlBinding? stagingSql = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The coordinator and every Web publisher use one process-local feed,
        // including composition-only hosts and model-free validation.
        services.TryAddSingleton<StatusEventFeed>();
        services.TryAddSingleton<FluxKnowledge.Application.Ports.IStatusEventPublisher>(
            provider => provider.GetRequiredService<StatusEventFeed>());

        NativeGoLiveRuntimeConfiguration? nativeRuntimeOptions = null;
        var accessEnabledValue = configuration["SourceAccess:Enabled"];
        if (accessEnabledValue is not null && !bool.TryParse(accessEnabledValue, out _))
            throw new InvalidOperationException("SourceAccess:Enabled must be true or false.");
        if (bool.TryParse(accessEnabledValue, out var accessEnabled) && accessEnabled)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(configuration["SourceAccess:PipeName"]))
                throw new InvalidOperationException("Enabled source-access recovery requires Windows and an explicit local PipeName.");
            services.AddSingleton<ISourceAccessRepairClient>(new WindowsSourceAccessRepairClient(configuration["SourceAccess:PipeName"]!));
        }
        if (strictProductionPaths)
        {
            nativeRuntimeOptions = ReadNativeGoLiveRuntimeOptions(configuration);
        }

        var indexRoot = strictProductionPaths
            ? LiveRootLayout.RequireExactProductionPathOverride(
                configuration[$"{UsearchIndexOptions.ConfigurationSectionName}:RootPath"],
                liveRoot.IndexRoot,
                $"{UsearchIndexOptions.ConfigurationSectionName}:RootPath")
            : configuration[$"{UsearchIndexOptions.ConfigurationSectionName}:RootPath"] ?? liveRoot.IndexRoot;
        var artifactRoot = strictProductionPaths
            ? LiveRootLayout.RequireExactProductionPathOverride(
                configuration["SourceArtifactStore:Root"],
                liveRoot.RetainedRoot,
                "SourceArtifactStore:Root")
            : configuration["SourceArtifactStore:Root"] ?? liveRoot.RetainedRoot;
        if (strictProductionPaths)
        {
            _ = LiveRootLayout.RequireExactProductionPathOverride(
                configuration[PrivatePcDataProtectionProviderFactory.LocalApplicationDataRootConfigurationKey],
                liveRoot.ConfigRoot,
                PrivatePcDataProtectionProviderFactory.LocalApplicationDataRootConfigurationKey);
            _ = LiveRootLayout.RequireExactProductionPathOverride(
                configuration[$"{SqlServerOptions.SectionName}:DataFilePath"],
                liveRoot.SqlDataFilePath,
                $"{SqlServerOptions.SectionName}:DataFilePath");
            _ = LiveRootLayout.RequireExactProductionPathOverride(
                configuration[$"{SqlServerOptions.SectionName}:LogFilePath"],
                liveRoot.SqlLogFilePath,
                $"{SqlServerOptions.SectionName}:LogFilePath");
        }
        var configuredSpoolRoots = ReadRoots(configuration, "Outlook:AllowedSpoolRoots").ToArray();
        if (strictProductionPaths && configuredSpoolRoots.Length > 1)
        {
            throw new InvalidOperationException(
                $"Outlook:AllowedSpoolRoots must contain only {liveRoot.SpoolRoot}.");
        }
        if (strictProductionPaths && configuredSpoolRoots.Length == 1)
        {
            _ = LiveRootLayout.RequireExactProductionPathOverride(
                configuredSpoolRoots[0],
                liveRoot.SpoolRoot,
                "Outlook:AllowedSpoolRoots:0");
        }

        var allowedRoots = configuration
            .GetSection("LocalIngress:AllowedRoots")
            .GetChildren()
            .Select(child => child.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!)
            .ToArray();
        var ingressOptions = nativeRuntimeOptions?.LocalIngress ?? new LocalIngressOptions(allowedRoots);
        _ = LocalIngressOptionsValidator.ValidateAndCanonicalise(ingressOptions);
        var operatorOrigin = configuration["LocalOperator:CanonicalOrigin"] ?? "http://127.0.0.1:5137";
        var segmentedPublicationEnabled = UsearchIndexOptions.IsSegmentedPublicationEnabled(configuration["IndexPublication:Mode"]);
        var productionStorageSafety = strictProductionPaths
            ? new LiveRootStorageSafety(
                liveRoot,
                productionStorageBindings?.PathInspector ?? FileSystemLiveRootPathInspector.Instance)
            : null;
        var persistedOutlookSpoolPolicy = new PersistedOutlookSpoolRootPolicy(
            liveRoot,
            productionStorageSafety ?? new LiveRootStorageSafety(liveRoot, FileSystemLiveRootPathInspector.Instance));

        services.AddSingleton(liveRoot);
        services.AddSingleton(persistedOutlookSpoolPolicy);
        services.AddSingleton<IDeploymentValidationHold, FileDeploymentValidationHold>();
        if (stagingSql is null) services.AddFluxKnowledgeSqlServer(configuration);
        else services.AddStagingFluxKnowledgeSqlServer(stagingSql);
        if (strictProductionPaths || stagingSql is not null)
            services.AddSingleton<IDatabaseStartupReadiness>(provider => new SqlDatabaseStartupReadiness(
                provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<SqlDatabaseStartupReadiness>>(), provider.GetService<IHostApplicationLifetime>(),
                segmentedPublicationEnabled));
        services.AddSingleton(new LocalOperatorOriginPolicy(operatorOrigin));
        services.AddSingleton<ILocalPrivateContentDisclosure, LocalPrivateContentDisclosure>();
        services.AddSingleton<CsharpDisclosureProofBuilder>();
        services.AddHttpContextAccessor();
        if (OperatingSystem.IsWindows())
            services.TryAddSingleton<IIndexGenerationReadLeaseFactory>(provider =>
                new WindowsIndexGenerationReadLeaseFactory(provider.GetRequiredService<UsearchIndexOptions>().RootPath));
        if (segmentedPublicationEnabled)
        {
            services.TryAddSingleton<IGpuInteractiveOwnerProbe, WindowsInteractiveGpuOwnerProbe>();
            services.AddSingleton<IIndexSegmentReadLeaseFactory>(new WindowsIndexSegmentReadLeaseFactory(indexRoot));
            services.AddSingleton(provider => new SqlSegmentRetirementOperations(
                provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
                new WindowsIndexProjectionFileStore(indexRoot), indexRoot, liveRoot.RecoveryRoot,
                provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<IGpuInteractiveOwnerProbe>()));
            services.AddScoped<IIndexSourceDeletionMaintenance>(provider => provider.GetRequiredService<SqlSegmentRetirementOperations>());
            services.AddScoped<IIndexProjectionMaintenance>(provider => provider.GetRequiredService<SqlSegmentRetirementOperations>());
        }
        if (strictProductionPaths)
        {
            services.AddProductionFluxKnowledgeUsearch(
                new UsearchIndexOptions(indexRoot),
                productionStorageSafety!,
                productionStorageBindings?.UsearchDirectoryCreator,
                segmentedEnabled: segmentedPublicationEnabled);
        }
        else
        {
            services.AddFluxKnowledgeUsearch(configuration, liveRoot.IndexRoot);
        }
        var sqlDataRoot = liveRoot.SqlDataRoot;
        var sqlLogRoot = liveRoot.SqlLogRoot;
        var ussearchRoot = indexRoot;
        var configuredSafetyRoots = ReadConfiguredSafetyRoots(configuration);
        var protectedRoots = new[]
        {
            AppContext.BaseDirectory,
            sqlDataRoot,
            sqlLogRoot,
            ussearchRoot
        }.Concat(configuredSafetyRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!strictProductionPaths)
        {
            artifactRoot = ContentAddressedSourceArtifactStore.ValidateRoot(artifactRoot, protectedRoots);
        }
        services.AddSingleton(ingressOptions);
        if (strictProductionPaths)
        {
            var dataProtectionStore = productionStorageBindings?.DataProtectionStore ??
                FileSystemPrivatePcDataProtectionStore.Instance;
            services.AddSingleton(_ => PrivatePcDataProtectionProviderFactory.CreateCursorCodec(
                liveRoot,
                productionStorageSafety!,
                dataProtectionStore));
            services.AddSingleton<INativeV1CursorCodec>(_ => PrivatePcDataProtectionProviderFactory.CreateNativeV1CursorCodec(
                liveRoot,
                productionStorageSafety!,
                dataProtectionStore));
            services.AddSingleton<ICorpusEvidenceCodec>(_ => PrivatePcDataProtectionProviderFactory.CreateCorpusEvidenceCodec(
                liveRoot, productionStorageSafety!, dataProtectionStore));
        }
        else
        {
            services.AddSingleton(_ => PrivatePcDataProtectionProviderFactory.CreateCursorCodec(liveRoot));
            services.AddSingleton<INativeV1CursorCodec>(_ => PrivatePcDataProtectionProviderFactory.CreateNativeV1CursorCodec(liveRoot));
            services.AddSingleton<ICorpusEvidenceCodec>(_ => PrivatePcDataProtectionProviderFactory.CreateCorpusEvidenceCodec(liveRoot));
        }
        services.AddSingleton<ISourceRootPathPolicy>(provider =>
        {
            var sqlOptions = provider.GetRequiredService<SqlServerOptions>();
            var ussearchOptions = provider.GetRequiredService<UsearchIndexOptions>();
            var resolvedProtectedRoots = new[]
            {
                AppContext.BaseDirectory,
                Path.GetDirectoryName(sqlOptions.DataFilePath)!,
                Path.GetDirectoryName(sqlOptions.LogFilePath)!,
                ussearchOptions.RootPath,
                artifactRoot
            }.Concat(configuredSafetyRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return new SourceRootPathPolicy(
                ingressOptions,
                new SourceRootPathPolicyOptions(resolvedProtectedRoots));
        });
        services.AddSingleton<IUtf8FileSourceReader, Utf8FileSourceReader>();
        services.AddScoped<IRetainedSourceReader>(provider => new SqlRetainedSourceReader(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            artifactRoot,
            provider.GetRequiredService<PersistedOutlookSpoolRootPolicy>()));
        services.AddScoped<ILocalRetainedDetailReader>(provider => new SqlLocalRetainedDetailReader(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            provider.GetRequiredService<IRetainedSourceReader>(),
            provider.GetRequiredService<ILocalPrivateContentDisclosure>()));
        services.AddScoped<ILocalRetainedCsharpCodeReader>(provider => new SqlLocalRetainedCsharpCodeReader(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            provider.GetRequiredService<ILocalRetainedDetailReader>(),
            provider.GetRequiredService<ILocalPrivateContentDisclosure>(),
            provider.GetRequiredService<LocalRetainedCsharpCodeSearchCursorCodec>()));
        services.AddSingleton<SqlSourceArtifactPublicationGate>();
        services.AddSingleton<ISourceArtifactPublicationGate>(provider => provider.GetRequiredService<SqlSourceArtifactPublicationGate>());
        services.AddSingleton<ISourceArtifactStore>(provider => new ContentAddressedSourceArtifactStore(
            artifactRoot,
            protectedRoots,
            publicationGate: provider.GetRequiredService<ISourceArtifactPublicationGate>(),
            sourceAccessRepairClient: provider.GetService<ISourceAccessRepairClient>()));
        services.AddSingleton<ISourceRetainedObservationStore>(provider => (ISourceRetainedObservationStore)provider.GetRequiredService<ISourceArtifactStore>());
        services.AddSingleton<ISourceDeletionFileStore>(_ => new WindowsSourceDeletionFileStore(
            artifactRoot,
            indexRoot));
        services.AddScoped<IRetainedArtifactWriter>(provider => new SqlRetainedArtifactWriter(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            artifactRoot,
            protectedRoots,
            provider.GetRequiredService<PersistedOutlookSpoolRootPolicy>(),
            provider.GetRequiredService<ISourceArtifactPublicationGate>()));
        services.AddSingleton(ReadRetainedProcessorOptions(
            configuration,
            strictProductionPaths,
            nativeRuntimeOptions?.LocalOcrEnabled == true));
        services.AddSingleton<IEmbeddingProvider, DeterministicTokenHashEmbeddingProvider>();
        services.AddScoped<ISearchService, HybridSearchService>();
        services.AddScoped<CorpusRetrievalService>();
        services.AddScoped<ICorpusRetrievalService>(provider => provider.GetRequiredService<CorpusRetrievalService>());
        services.AddScoped<ICorpusLexicalRetrievalService>(provider => provider.GetRequiredService<CorpusRetrievalService>());
        services.AddSingleton(new CodexPromptContextOptions(
            configuration.GetValue<bool?>("Codex:PromptContextEnabled") ?? true));
        services.AddScoped<ICodexPromptContextService, CodexPromptContextService>();
        services.AddScoped<SqlNativeOperationStore>();
        services.AddScoped(provider =>
        {
            var files = provider.GetRequiredService<DerivedIndexFileSystem>();
            return new SqlIndexRetentionOperations(provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
                new(indexRoot, liveRoot.RecoveryRoot,
                    path => files.TryCanonicalIntendedGenerationPath(path, out var canonical) ? canonical : null,
                    files.IsValidDirectory, productionStorageSafety is null ? null : productionStorageSafety.ValidateBeforeIo),
                provider.GetService<IGpuInteractiveOwnerProbe>());
        });
        services.AddScoped<INativeOperationStore>(provider => provider.GetRequiredService<SqlNativeOperationStore>());
        services.AddScoped<SqlKnowledgeStore>();
        services.AddScoped<IKnowledgeStore>(provider => provider.GetRequiredService<SqlKnowledgeStore>());
        services.AddScoped<IKnowledgeCommandService, KnowledgeCommandService>();
        services.AddScoped<IKnowledgeQueryService, KnowledgeQueryService>();
        services.AddScoped<INativeCorpusActionStore, SqlNativeCorpusActionStore>();
        services.AddScoped<INativeV1ProjectionReader, SqlNativeV1ProjectionReader>();
        services.AddScoped<NativeCorpusQueryService>();
        services.AddScoped<NativeCorpusCommandService>();
        services.AddScoped<NativeCodeQueryService>();
        services.AddScoped<NativeCodeFeedbackService>();
        services.AddScoped<NativeOperationsStatusService>();
        services.AddScoped<NativeAuditQueryService>();
        services.AddScoped<INativeV1Facade, NativeV1Facade>();
        services.AddScoped<ICodexHookAuditWriter, SqlCodexHookAuditWriter>();
        services.AddFluxKnowledgeOutboxWorkers();
        services.AddScoped<SqlSourceRootStore>();
        services.AddScoped<ISourceRootStore>(provider => provider.GetRequiredService<SqlSourceRootStore>());
        services.AddScoped<SqlSourceDeletionStore>(provider => new SqlSourceDeletionStore(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<PaddleOcrVlmExecutionRegistry>(),
            provider.GetService<IGpuInteractiveOwnerProbe>(),
            provider.GetService<EmbeddingGpuRuntime>(), provider.GetService<EmbeddingGpuExecutor>(),
            provider.GetService<ICorpusAnnPreparationSignal>()));
        services.AddScoped<ISourceDeletionStore>(provider => provider.GetRequiredService<SqlSourceDeletionStore>());
        services.AddScoped<SourceDeletionCoordinator>();
        services.AddScoped<SqlSourceActivityStore>();
        services.AddScoped<ISourceActivityStore>(provider => provider.GetRequiredService<SqlSourceActivityStore>());
        services.AddScoped<ISourceCapabilityStore>(provider => provider.GetRequiredService<SqlSourceActivityStore>());
        services.AddScoped<SqlSourceScanStore>();
        services.AddScoped<ISourceScanStore>(provider => provider.GetRequiredService<SqlSourceScanStore>());
        services.AddScoped<ISourceScanControlStore>(provider => provider.GetRequiredService<SqlSourceScanStore>());
        services.AddScoped<ISourceFileEnumerator, LocalSourceEnumerator>();
        var sourceJournalOptions = configuration.GetSection("SourceJournal").Get<SourceJournalOptions>() ?? new();
        if (sourceJournalOptions.PollSeconds is < 1 or > 60) throw new InvalidOperationException("Source journal poll seconds must be between 1 and 60.");
        if (sourceJournalOptions.MetadataEntriesPerSecond is < 1 or > 4096) throw new InvalidOperationException("Source metadata rate must be between 1 and 4096 entries per second.");
        sourceJournalOptions.ApprovedVolumes = sourceJournalOptions.ApprovedVolumes.Select(WindowsSourceChangeJournalReader.CanonicalVolume).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (sourceJournalOptions.Enabled && sourceJournalOptions.ApprovedVolumes.Length == 0) throw new InvalidOperationException("Source journal requires approved volumes.");
        services.AddSingleton(sourceJournalOptions);
        services.TryAddSingleton<WindowsSourceChangeJournalReader>();
        services.AddSingleton<ISourceChangeJournalReader>(provider => sourceJournalOptions.PipeName is null
            ? new AllowlistedDirectJournalReader(sourceJournalOptions, provider.GetRequiredService<WindowsSourceChangeJournalReader>()) : OperatingSystem.IsWindows()
                ? new SourceJournalPipeClient(sourceJournalOptions) : throw new PlatformNotSupportedException("Source journal helper requires Windows."));
        services.AddSingleton<ISourceJournalVolumeInventory, WindowsSourceJournalVolumeInventory>();
        services.AddSingleton<SourceJournalOperator>();
        services.AddSingleton(new SourceJournalAllowlistHandoff(configuration["SourceJournalAllowlistOperator:Origin"]));
        services.AddSingleton<ISourceObservationReader, WindowsSourceObservationReader>();
        services.AddSingleton<SourceWorkAdmission>();
        services.AddSingleton<ISourceWorkAdmission>(provider => provider.GetRequiredService<SourceWorkAdmission>());
        services.AddSingleton<ISourceRemovalReconciler, SqlSourceRemovalReconciler>();
        services.AddSingleton<SqlSourceWorkRecoveryProgress>();
        services.AddScoped<ISourceWorkRecovery, SqlSourceWorkRecovery>();
        services.AddScoped<ISourceWorkRetirement, SqlSourceWorkRetirement>();
        services.AddScoped<SqlSourceIncrementalCoordinator>();
        services.AddScoped<ISourceIncrementalCoordinator>(provider => provider.GetRequiredService<SqlSourceIncrementalCoordinator>());
        services.AddScoped<SqlSourceVerificationStore>();
        services.AddScoped<ISourceVerificationStore>(provider => provider.GetRequiredService<SqlSourceVerificationStore>());
        services.AddScoped<ISourceVerificationExecutionStore>(provider => provider.GetRequiredService<SqlSourceVerificationStore>());
        services.AddScoped<ISourceVerificationScheduler>(provider => provider.GetRequiredService<SqlSourceVerificationStore>());
        services.AddSingleton<ISourceVerificationReaderSlot>(_ => OperatingSystem.IsWindows()
            ? new WindowsSourceVerificationReaderSlot(liveRoot.RuntimeRoot) : throw new PlatformNotSupportedException("Source verification requires Windows."));
        services.AddScoped<SourceScanWorker>();
        services.AddScoped<ISourceScanner, SourceWorkScanner>();
        services.AddSingleton<ChannelSourceScanWakeSignal>();
        services.AddSingleton<ISourceScanWakeSignal>(provider => provider.GetRequiredService<ChannelSourceScanWakeSignal>());
        if (sourceJournalOptions.Enabled) services.AddSingleton<ISourceJournalWakeSignal, ChannelSourceJournalWakeSignal>();
        services.AddScoped<SourceRootService>();
        services.AddScoped<SourceScanControlService>();
        var workersEnabled = configuration.GetValue<bool>("Worker:Enabled");
        if (workersEnabled)
        {
            services.AddSingleton<IHostedService, SourceWorkRecoveryService>();
            services.AddSingleton<SqlSourceRootWatchStore>();
            services.AddSingleton<ISourceRootWatchStore>(provider => provider.GetRequiredService<SqlSourceRootWatchStore>());
            services.AddSingleton<SourceWatchCoordinator>();
            services.AddSingleton<IHostedService, SourceReconciliationService>();
            if (sourceJournalOptions.Enabled) services.AddSingleton<IHostedService, SourceChangeJournalService>();
            services.AddSingleton<IHostedService, LocalSourceRootWatchHostedService>();
            services.AddSingleton<IHostedService, CodeDisclosureProofRecoveryService>();
        }
        services.AddScoped<SourceRootProjectionReader>();
        services.AddScoped<ISourceRootProjectionReader>(provider => provider.GetRequiredService<SourceRootProjectionReader>());
        services.AddScoped<SourceRootPageState>();
        services.AddScoped<SourceRootDetailPageState>(provider => new SourceRootDetailPageState(
            provider.GetRequiredService<ISourceRootProjectionReader>(),
            provider.GetService<IDeferredContentReprocessor>(),
            provider.GetRequiredService<IOperatorEventProjectionReader>()));
        services.AddScoped<RetainedBranchDetailPageState>();
        services.AddScoped<RetainedCsharpCodeDetailPageState>();
        services.AddScoped<RetainedCsharpCodeSearchPageState>();
        services.AddScoped<SqlOutlookCaptureStore>();
        services.AddScoped<IOutlookCaptureStore>(provider => provider.GetRequiredService<SqlOutlookCaptureStore>());
        services.AddScoped<IOutlookCaptureRecoveryStore>(provider => provider.GetRequiredService<SqlOutlookCaptureStore>());
        var outlookRecoveryOptions = ReadOutlookRecoveryOptions(configuration);
        services.AddSingleton(outlookRecoveryOptions);
        if (outlookRecoveryOptions.Enabled)
        {
            services.AddSingleton<IHostedService, OutlookCaptureRecoveryService>();
            services.AddScoped<SqlOutlookWatchedBundleReader>();
            services.AddScoped<SqlOutlookWatchedPublicationStore>();
            services.AddSingleton<IHostedService, OutlookWatchedExportPublisher>();
        }
        services.AddScoped<IOutlookOperatorPolicy, LocalOutlookOperatorPolicy>();
        services.AddScoped<LocalOutlookConnectionContext>();
        services.AddScoped<IOutlookProjectionReader, SqlOutlookProjectionReader>();
        services.AddScoped<OutlookPageState>();
        services.AddSingleton(new OutlookSpoolPolicyOptions(
            strictProductionPaths || configuredSpoolRoots.Length == 0
                ? [liveRoot.SpoolRoot]
                : configuredSpoolRoots,
            ReadPositiveLong(configuration["Outlook:MinimumSpoolAvailableBytes"], OutlookSpoolPolicyOptions.DefaultMinimumAvailableBytes)));
        services.AddSingleton<LocalOutlookSpoolValidator>();
        services.AddSingleton<IOutlookSpoolValidator>(provider => provider.GetRequiredService<LocalOutlookSpoolValidator>());
        services.AddSingleton<IOutlookSpoolHealthReader>(provider => provider.GetRequiredService<LocalOutlookSpoolValidator>());
        services.AddScoped<IOperatorActionStore, SqlOperatorActionStore>();
        services.AddScoped<OperatorActionService>();
        services.AddScoped<LocalOperatorConnectionContext>();
        services.AddScoped<ILocalOperatorPolicy, LocalOperatorPolicy>();
        services.AddScoped<GuidedRecoveryActions>();
        services.AddScoped<IFileAttentionPreferences, FileAttentionPreferences>();
        services.AddScoped<OperatorActionPageState>();
        services.AddScoped<RetainedRecoveryNativeCommands>();
        var localOcrEnabled = nativeRuntimeOptions?.LocalOcrEnabled == true;
        if (localOcrEnabled)
        {
            AddFixedLocalOcrServices(services);
        }
        if (stagingSql is null) services.AddFluxKnowledgeGpuScheduler();
        var hybridSetting = configuration["Search:HybridPassagesEnabled"];
        if (hybridSetting is not null && !bool.TryParse(hybridSetting, out _))
            throw new InvalidOperationException("hybrid-search-setting-invalid");
        var hasHybridSearch = bool.TryParse(hybridSetting, out var hybridEnabled) && hybridEnabled;
        var transcription = MediaTranscriptionComposition.ReadOptions(configuration);
        var transcriptionEnabled = transcription.SourceRootIds.Count > 0;
        if (transcriptionEnabled && (!workersEnabled || !hasHybridSearch || !localOcrEnabled))
            throw new InvalidOperationException("media-transcription-requires-the-shared-gpu-and-source-workers");
        if (hasHybridSearch)
        {
            // Reuse the provisioned physical slot, OCR adapter and recovery graph.
            if (!localOcrEnabled) throw new InvalidOperationException("hybrid-search-requires-shared-ocr-runtime");
            var warmingSetting = configuration["Gpu:ModelWarmingEnabled"];
            var warming = true;
            if (warmingSetting is not null && !bool.TryParse(warmingSetting, out warming))
                throw new InvalidOperationException("gpu-model-warming-setting-invalid");
            BgeSearchRuntimeComposition.Add(services, enableWindowBackfill: strictProductionPaths,
                transcriptionEnabled ? MediaTranscriptionLocalRuntime.Profile : null, enableModelWarming: warming);
        }
        if (localOcrEnabled)
        {
            // Recover previously admitted work whenever the physical slot remains in service.
            MediaTranscriptionComposition.Add(services, transcription);
            services.AddSingleton<IHostedService, PaddleOcrVlmCompletionRecoveryService>();
        }
        services.AddSingleton(OverviewReadOptions.FromConfiguration(configuration));
        services.AddSingleton<OverviewSnapshotCoordinator>();
        services.AddScoped<IProjectionReader, SqlProjectionReader>();
        services.AddScoped<ICorpusProjectionReader, SqlCorpusProjectionReader>();
        services.AddScoped<IOperatorEventProjectionReader, SqlOperatorEventProjectionReader>();
        services.AddScoped<Components.Corpus.CorpusPageState>();
        services.AddScoped<Components.Corpus.CorpusDetailPageState>();
        services.AddScoped<Components.Events.EventsPageState>();
        services.AddScoped<IStageWorker, CanonicalIndexStageWorker>();
        services.AddScoped<IStageWorker, EmbedStageWorker>();
        services.AddScoped<IStageWorker, PublishStageWorker>();
        if (strictProductionPaths)
        {
            RemoveUnapprovedHostedServiceRegistrations(services, nativeRuntimeOptions!);
        }
        return services;
    }

    private static void RemoveUnapprovedHostedServiceRegistrations(
        IServiceCollection services,
        NativeGoLiveRuntimeConfiguration runtime)
    {
        var unapprovedHostedServiceTypes = new HashSet<Type>();
        if (!runtime.LocalOcrEnabled)
        {
            unapprovedHostedServiceTypes.Add(typeof(GpuSchedulerService));
            unapprovedHostedServiceTypes.Add(typeof(GpuExecutorDispatchRecoveryService));
            unapprovedHostedServiceTypes.Add(typeof(PaddleOcrVlmCapacityBootstrapService));
            unapprovedHostedServiceTypes.Add(typeof(PaddleOcrVlmCompletionRecoveryService));
        }
        if (!runtime.OutlookEnabled)
        {
            unapprovedHostedServiceTypes.Add(typeof(OutlookCaptureRecoveryService));
            unapprovedHostedServiceTypes.Add(typeof(OutlookWatchedExportPublisher));
        }
        for (var index = services.Count - 1; index >= 0; index--)
        {
            var descriptor = services[index];
            if (unapprovedHostedServiceTypes.Contains(descriptor.ServiceType) ||
                descriptor.ImplementationType is { } implementationType &&
                unapprovedHostedServiceTypes.Contains(implementationType))
            {
                services.RemoveAt(index);
            }
        }
    }

    private static void AddFixedLocalOcrServices(IServiceCollection services)
    {
        PaddleOcrVlmRuntimeContract.AssertFrozenSettings();
        services.TryAddSingleton<ILocalModelStore>(
            _ => new LocalModelStore(WindowsModelVerificationFiles.OpenProduction));
        services.AddSingleton<PaddleOcrVlmModelGate>();
        services.AddScoped<IPdfPageRasterizer, SyncfusionPdfPageRasterizer>();
        services.AddScoped<IDocumentOcrExecutor, PaddleOcrVlmLocalExecutor>();
        services.AddSingleton<IDocumentOcrProcessRecovery, DocumentOcrProcessRecovery>();
        services.AddScoped<SqlDocumentOcrStore>(provider => new SqlDocumentOcrStore(
            provider.GetRequiredService<IDbContextFactory<FluxKnowledgeDbContext>>(),
            provider.GetRequiredService<GpuSchedulerCoordinator>(),
            provider.GetRequiredService<TimeProvider>(), sourceAdmission: provider.GetRequiredService<ISourceWorkAdmission>()));
        services.Replace(ServiceDescriptor.Scoped<IDocumentOcrHandoff>(provider =>
            provider.GetRequiredService<SqlDocumentOcrStore>()));
        services.Replace(ServiceDescriptor.Scoped<IDocumentOcrResultReader>(provider =>
            provider.GetRequiredService<SqlDocumentOcrStore>()));
        services.AddSingleton(new GpuSchedulerOptions(
            maxBatchItems: 1,
            maxBatchEstimatedBytes: PaddleOcrVlmRuntimeContract.EstimatedDocumentBytes,
            capacityDeferralCap: TimeSpan.FromMinutes(5),
            fallbackInterval: TimeSpan.FromMinutes(1),
            unresponsiveDiagnosticAge: TimeSpan.FromMinutes(10)));
        services.Replace(ServiceDescriptor.Singleton<IGpuAdmissionGate, PaddleOcrVlmAdmissionGate>());
        services.AddSingleton<PaddleOcrVlmCompletionCoordinator>();
        services.AddSingleton<PaddleOcrVlmExecutionRegistry>();
        services.AddSingleton<PaddleOcrVlmCancellationCoordinator>();
        services.AddSingleton<PaddleOcrVlmExecutorAdapter>();
        services.AddSingleton<IGpuExecutorAdapter>(provider =>
            provider.GetRequiredService<PaddleOcrVlmExecutorAdapter>());
        // Bootstrap waits asynchronously for SQL. Every scheduler admission still proves the
        // exact slot transactionally; missing, reserved or uncertain capacity cannot admit work.
        services.AddSingleton<IHostedService, PaddleOcrVlmCapacityBootstrapService>();
    }

    private static IReadOnlyList<string> ReadConfiguredSafetyRoots(IConfiguration configuration) =>
        [
            .. ReadRoots(configuration, "SourceRootPolicy:ProtectedRoots"),
            .. ReadRoots(configuration, "SourceRootPolicy:SecretRoots"),
            .. ReadRoots(configuration, "SourceRootPolicy:CacheRoots"),
            .. ReadRoots(configuration, "SourceArtifactStore:ProtectedRoots")
        ];

    private static IEnumerable<string> ReadRoots(IConfiguration configuration, string section) =>
        configuration.GetSection(section).GetChildren()
            .Select(child => child.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!);

    private static long ReadPositiveLong(string? configured, long defaultValue) =>
        long.TryParse(configured, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : defaultValue;

    internal static RetainedProcessorOptions ReadRetainedProcessorOptions(
        IConfiguration configuration,
        bool enableImplementedProcessorsByDefault = false,
        bool imageDocumentOcrEnabled = false)
    {
        var section = RetainedProcessorOptions.ConfigurationSectionName;
        var configuredBatchSize = configuration[$"{section}:AutomaticReplayBatchSize"];
        var batchSize = RetainedProcessorOptions.MaximumAutomaticReplayBatchSize;
        if (configuredBatchSize is not null &&
            (!int.TryParse(
                configuredBatchSize,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out batchSize) ||
             batchSize is < 1 or > RetainedProcessorOptions.MaximumAutomaticReplayBatchSize))
        {
            throw new InvalidOperationException(
                $"{section}:AutomaticReplayBatchSize must be between 1 and {RetainedProcessorOptions.MaximumAutomaticReplayBatchSize}.");
        }

        return new RetainedProcessorOptions
        {
            ArchiveZipExpandEnabled = ReadProcessorEnabled(configuration, $"{section}:ArchiveZipExpandEnabled", enableImplementedProcessorsByDefault),
            ArchiveTarExpandEnabled = ReadProcessorEnabled(configuration, $"{section}:ArchiveTarExpandEnabled", enableImplementedProcessorsByDefault),
            OoxmlDocumentStructuralExtractEnabled = ReadProcessorEnabled(configuration, $"{section}:OoxmlDocumentStructuralExtractEnabled", enableImplementedProcessorsByDefault),
            CsharpCodeEnabled = ReadProcessorEnabled(configuration, $"{section}:CsharpCodeEnabled", true),
            MediaMetadataEnabled = ReadProcessorEnabled(configuration, $"{section}:MediaMetadataEnabled", enableImplementedProcessorsByDefault),
            ImageDocumentOcrEnabled = imageDocumentOcrEnabled,
            AutomaticReplayBatchSize = batchSize
        };
    }

    private static Type? HostedServiceType(ServiceDescriptor descriptor)
    {
        if (ReferenceEquals(descriptor, BgeSearchRuntimeComposition.ResidencyHostedService))
            return typeof(GpuModelResidencyRuntime);
        // A typed residency registration would construct a second owner instead of sharing the runtime.
        if (descriptor.ImplementationType is { } implementationType)
            return implementationType == typeof(GpuModelResidencyRuntime) ? null : implementationType;
        return descriptor.ImplementationFactory?.Method.Name.Contains(
            nameof(OutboxWorkerServiceCollectionExtensions.AddFluxKnowledgeOutboxWorkers),
            StringComparison.Ordinal) == true
            ? typeof(OutboxPumpService)
            : null;
    }

    private static bool ReadProcessorEnabled(IConfiguration configuration, string key, bool defaultValue) =>
        configuration[key] is not { } configured
            ? defaultValue
            : bool.TryParse(configured, out var enabled) && enabled;

    internal static OutlookCaptureRecoveryOptions ReadOutlookRecoveryOptions(IConfiguration configuration)
    {
        var section = OutlookCaptureRecoveryOptions.ConfigurationSectionName;
        var configuredEnabled = configuration[$"{section}:Enabled"];
        if (configuredEnabled is not null && !bool.TryParse(configuredEnabled, out _))
        {
            throw new InvalidOperationException($"{section}:Enabled must be true or false.");
        }

        var options = new OutlookCaptureRecoveryOptions
        {
            Enabled = bool.TryParse(configuredEnabled, out var enabled) && enabled,
            HintDebounce = TimeSpan.FromSeconds(ReadBoundedSeconds(
                configuration[$"{section}:HintDebounceSeconds"],
                $"{section}:HintDebounceSeconds",
                5,
                1,
                60)),
            RecoveryCadence = TimeSpan.FromSeconds(ReadBoundedSeconds(
                configuration[$"{section}:RecoveryCadenceSeconds"],
                $"{section}:RecoveryCadenceSeconds",
                60,
                30,
                900)),
            StaleLeaseAge = TimeSpan.FromSeconds(ReadBoundedSeconds(
                configuration[$"{section}:StaleLeaseSeconds"],
                $"{section}:StaleLeaseSeconds",
                600,
                60,
                3600))
        };
        options.Validate();
        return options;
    }

    private static int ReadBoundedSeconds(
        string? configured,
        string configurationKey,
        int defaultValue,
        int minimum,
        int maximum)
    {
        if (configured is null)
        {
            return defaultValue;
        }
        if (!int.TryParse(
                configured,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var value) || value < minimum || value > maximum)
        {
            throw new InvalidOperationException(
                $"{configurationKey} must be between {minimum} and {maximum} seconds.");
        }

        return value;
    }
}

internal sealed record ProductionStorageTestBindings(
    ILiveRootPathInspector PathInspector,
    IUsearchDirectoryCreator UsearchDirectoryCreator,
    IPrivatePcDataProtectionStore DataProtectionStore);
