using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Orchestration;
using GuidewireSalesforceEtl.Infrastructure.Migration;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure;

public static class DependencyInjection
{
    public const string GuidewireConnectionStringName = "GuidewireOds";

    public static IServiceCollection AddGuidewireSalesforceEtl(
        this IServiceCollection services,
        IConfiguration configuration,
        bool forceInMemoryOds = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<SalesforceOptions>(configuration.GetSection(SalesforceOptions.SectionName));
        services.Configure<EtlJobOptions>(configuration.GetSection(EtlJobOptions.SectionName));

        bool useInMemoryOds = forceInMemoryOds
            || configuration.GetValue<bool>($"{EtlJobOptions.SectionName}:{nameof(EtlJobOptions.UseInMemoryOds)}");

        if (useInMemoryOds)
        {
            services.AddSingleton<InMemoryGuidewireOdsStore>();
            services.AddSingleton<IGuidewireOdsReader>(sp => sp.GetRequiredService<InMemoryGuidewireOdsStore>());
            services.AddSingleton<IEtlStateStore>(sp => sp.GetRequiredService<InMemoryGuidewireOdsStore>());
            services.AddSingleton<IGuidewireOdsSeeder>(sp => sp.GetRequiredService<InMemoryGuidewireOdsStore>());
        }
        else
        {
            string connectionString = configuration.GetConnectionString(GuidewireConnectionStringName)
                ?? throw new InvalidOperationException(
                    $"ConnectionStrings:{GuidewireConnectionStringName} is missing from configuration.");

            services.AddSingleton<IGuidewireOdsReader>(sp =>
                new SqlGuidewireOdsReader(connectionString, sp.GetRequiredService<IOptions<EtlJobOptions>>()));

            services.AddSingleton<IEtlStateStore>(sp =>
                new SqlEtlStateStore(connectionString, sp.GetRequiredService<IOptions<EtlJobOptions>>()));

            services.AddSingleton<IGuidewireOdsSeeder>(sp =>
                new SqlGuidewireOdsSeeder(
                    connectionString,
                    sp.GetRequiredService<IOptions<EtlJobOptions>>(),
                    sp.GetRequiredService<ILogger<SqlGuidewireOdsSeeder>>()));
        }

        bool useMockSalesforce = configuration.GetValue($"{SalesforceOptions.SectionName}:{nameof(SalesforceOptions.UseMock)}", defaultValue: true);

        if (useMockSalesforce)
        {
            services.AddSingleton<MockSalesforceBulkClient>();
            services.AddSingleton<ISalesforceBulkClient>(sp => sp.GetRequiredService<MockSalesforceBulkClient>());
        }
        else
        {
            services
                .AddHttpClient<ISalesforceAuthClient, SalesforceAuthClient>()
                .AddPolicyHandler((sp, _) =>
                    SalesforceResiliencePolicies.CreateRetryPolicy(
                        sp.GetRequiredService<IOptions<SalesforceOptions>>().Value,
                        sp.GetRequiredService<ILogger<SalesforceAuthClient>>()));

            services
                .AddHttpClient<ISalesforceBulkClient, SalesforceBulkApiClient>()
                .AddPolicyHandler((sp, _) =>
                    SalesforceResiliencePolicies.CreateRetryPolicy(
                        sp.GetRequiredService<IOptions<SalesforceOptions>>().Value,
                        sp.GetRequiredService<ILogger<SalesforceBulkApiClient>>()));
        }

        services.AddTransient<EtlSyncOrchestrator>();

        return services;
    }

    public static IServiceCollection AddMigrationToolkit(
        this IServiceCollection services,
        IConfiguration configuration,
        IGenericSourceReader sourceReader,
        IMigrationStateStore stateStore,
        bool useMockSalesforce,
        bool confirmSandbox = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(sourceReader);
        ArgumentNullException.ThrowIfNull(stateStore);

        services.Configure<SalesforceOptions>(options =>
        {
            configuration.GetSection(SalesforceOptions.SectionName).Bind(options);
            options.UseMock = useMockSalesforce;
            options.ConfirmSandbox = confirmSandbox;
        });

        services.AddSingleton(sourceReader);
        services.AddSingleton<IMigrationStateStore>(stateStore);
        services.AddSingleton<IEtlStateStore>(stateStore);

        if (useMockSalesforce)
        {
            services.AddSingleton<MockSalesforceBulkClient>();
            services.AddSingleton<ISalesforceBulkClient>(sp => sp.GetRequiredService<MockSalesforceBulkClient>());
        }
        else
        {
            services
                .AddHttpClient<ISalesforceAuthClient, SalesforceAuthClient>()
                .AddPolicyHandler((sp, _) =>
                    SalesforceResiliencePolicies.CreateRetryPolicy(
                        sp.GetRequiredService<IOptions<SalesforceOptions>>().Value,
                        sp.GetRequiredService<ILogger<SalesforceAuthClient>>()));

            services
                .AddHttpClient<ISalesforceBulkClient, SalesforceBulkApiClient>()
                .AddPolicyHandler((sp, _) =>
                    SalesforceResiliencePolicies.CreateRetryPolicy(
                        sp.GetRequiredService<IOptions<SalesforceOptions>>().Value,
                        sp.GetRequiredService<ILogger<SalesforceBulkApiClient>>()));
        }

        services.AddTransient<ConfigDrivenSyncOrchestrator>();
        return services;
    }
}
