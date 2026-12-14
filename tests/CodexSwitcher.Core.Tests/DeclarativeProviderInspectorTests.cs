using System.Net;
using System.Text;
using System.Text.Json;
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Infra.Providers.Inspection;
using Llm.ProviderKit.Inspection;
using Xunit;

namespace CodexSwitcher.Core.Tests;

public sealed class DeclarativeProviderInspectorTests
{
    private sealed class DocumentedGenericUsageStrategy : CodexSwitcher.Core.Providers.Contracts.IGenericProviderBillingStrategy
    {
        public string Id => "documented-test-usage";
        public int Order => 10;

        public ProviderCapabilityRecipe? CreateRecipe(Uri providerOrigin) =>
            string.Equals(providerOrigin.Host, "custom-proxy.internal", StringComparison.OrdinalIgnoreCase)
                ? new ProviderCapabilityRecipe
                {
                    Status = CapabilityStatus.Supported,
                    Strategy = "json-http",
                    Requests =
                    [
                        new RecipeRequest
                        {
                            Id = "usage",
                            Method = "GET",
                            Path = "/usage",
                            Auth = "bearer",
                        }
                    ],
                    Outputs = new RecipeResponseMapping
                    {
                        Used = new JsonFieldMapping
                        {
                            RequestId = "usage",
                            Pointer = "/total",
                            Type = "decimal",
                        }
                    }
                }
                : null;
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public List<HttpRequestMessage> RequestHistory { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage>? ResponseFactory { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            RequestHistory.Add(request);

            if (ResponseFactory != null)
                return Task.FromResult(ResponseFactory(request));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{ \"data\": [] }", Encoding.UTF8, "application/json")
            });
        }
    }

    private static ProviderDescriptor CreateTestDescriptor(
        string id = "test-provider",
        string host = "api.provider.test",
        CapabilityStatus modelsStatus = CapabilityStatus.Supported,
        CapabilityStatus balanceStatus = CapabilityStatus.Supported)
    {
        return new ProviderDescriptor
        {
            Id = id,
            DisplayName = "Test Provider",
            Match = new ProviderMatchCriteria { ExactHosts = new List<string> { host } },
            TrustedHosts = new List<string> { host },
            Routes = new List<ProviderRoute>
            {
                new() { Id = "primary", BaseUrl = $"https://{host}/v1", DisplayName = "Primary" }
            },
            Capabilities = new ProviderCapabilities
            {
                Models = new ProviderCapabilityRecipe
                {
                    Status = modelsStatus,
                    Strategy = "openai-models",
                    Request = new RecipeRequest { Method = "GET", Path = "/models", Auth = "bearer" }
                },
                Balance = new ProviderCapabilityRecipe
                {
                    Status = balanceStatus,
                    Strategy = "json-http",
                    Request = new RecipeRequest { Method = "GET", Path = "/balance", Auth = "bearer" },
                    Response = new RecipeResponseMapping
                    {
                        Balance = new JsonFieldMapping { Pointer = "/data/balance", Type = "decimal" },
                        Used = new JsonFieldMapping { Pointer = "/data/used", Type = "decimal" },
                        Limit = new JsonFieldMapping { Pointer = "/data/limit", Type = "decimal" },
                        Currency = new CurrencyMapping { Literal = "USD" }
                    }
                },
                Usage = new ProviderCapabilityRecipe { Status = CapabilityStatus.Unknown, Strategy = "unknown" }
            }
        };
    }

    [Fact]
    public async Task CatalogModelMetadataSurvivesAdapterAndStaysScopedToTheConnection()
    {
        const string slug = "same:exact-slug";
        var mock = new MockHttpHandler
        {
            ResponseFactory = request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.Host == "api.one.test"
                    ? """{"data":[{"id":"same:exact-slug","window":42000,"efforts":["low","medium"],"suggested":"medium","input":["text","image"]}]}"""
                    : """{"data":[{"id":"same:exact-slug","window":96000,"efforts":["high"],"suggested":"high","input":["text"]}]}""",
                    Encoding.UTF8, "application/json"),
            },
        };
        using var client = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(client);
        foreach (var (host, limit, efforts, suggested) in new[]
        {
            ("api.one.test", 42000L, new[] { "low", "medium" }, "medium"),
            ("api.two.test", 96000L, new[] { "high" }, "high"),
        })
        {
            var descriptor = CreateTestDescriptor(host: host);
            descriptor.Capabilities.Models!.Response = new RecipeResponseMapping
            {
                ModelMetadata = new()
                {
                    ContextWindowPointer = "/window",
                    ReasoningEffortsPointer = "/efforts",
                    DefaultReasoningEffortPointer = "/suggested",
                    InputModalitiesPointer = "/input",
                },
            };
            descriptor = JsonSerializer.Deserialize<ProviderDescriptor>(JsonSerializer.SerializeToUtf8Bytes(descriptor))!;
            Assert.True(ProviderCatalogLoader.ValidateProviderDescriptor(descriptor, out var error), error);
            var profile = new CodexSwitcher.Core.Providers.Models.ApiProviderProfile { BaseUrl = $"https://{host}/v1" };
            var snapshot = await inspector.DiscoverModelsAsync(descriptor, profile.BaseUrl, "synthetic-key");
            Assert.Equal(slug, Assert.Single(snapshot.Models));
            profile.ModelInventory = new();
            var scope = profile.GetModelObservationScope("synthetic-revision");
            profile.ModelInventory.ApplyModelObservation(snapshot with { ModelObservationScope = scope });
            var partial = snapshot with
            {
                ModelObservationScope = scope,
                ModelListComplete = false,
                ModelMetadata = new Dictionary<string, Llm.ProviderKit.Models.ProviderModelMetadata>(),
            };
            profile.ModelInventory.ApplyModelObservation(partial);
            profile.ModelInventory = JsonSerializer.Deserialize<CodexSwitcher.Core.Providers.Models.ApiProviderModelInventory>(
                JsonSerializer.Serialize(profile.ModelInventory))!;
            var model = Assert.Single(profile.ModelInventory.Models);
            var resolver = new CodexSwitcher.Core.Providers.Services.EffectiveModelDescriptorResolver();
            var effective = resolver.ResolveDescriptor(model, profile, currentObservationScope: scope);
            Assert.Equal(slug, effective.Slug);
            Assert.Equal(limit, effective.ContextWindow);
            Assert.Equal(efforts, effective.SupportedReasoningEfforts);
            Assert.Equal(suggested, effective.DefaultReasoningEffort);
            var images = host == "api.one.test";
            Assert.Equal(images, effective.KnownImageSupport);
            var inputModalities = Assert.IsType<string[]>(resolver.BuildCatalogEntry(effective)["input_modalities"]);
            Assert.Equal(images ? "text,image" : "text", string.Join(',', inputModalities));
            model.UserVision = !images;
            profile.ModelInventory.ApplyModelObservation(partial);
            Assert.Equal(!images, resolver.ResolveDescriptor(model, profile, currentObservationScope: scope).KnownImageSupport);
            model.UserVision = null;
            Assert.Equal(images, resolver.ResolveDescriptor(model, profile, currentObservationScope: scope).KnownImageSupport);

            var changedScope = profile.GetModelObservationScope("changed-credential-revision");
            var stale = resolver.ResolveDescriptor(model, profile, currentObservationScope: changedScope);
            Assert.Null(stale.KnownImageSupport);
            Assert.Null(stale.ContextWindow);
            Assert.Null(stale.DefaultReasoningEffort);
            profile.ModelInventory.ApplyModelObservation(partial with
            {
                ModelObservationScope = changedScope,
            });
            var reset = resolver.ResolveDescriptor(model, profile);
            Assert.Null(reset.KnownImageSupport);
            Assert.Null(reset.DefaultReasoningEffort);
            Assert.Empty(reset.SupportedReasoningEfforts!);
        }
        Assert.Equal(2, mock.RequestHistory.Count);
    }

    [Theory]
    [InlineData("""{"id":"fixture","efforts":["low","high","max"]}""", false, "high")]
    [InlineData("""{"id":"fixture","efforts":["low","max"],"suggested":"max"}""", false, "max")]
    [InlineData("""{"id":"fixture","efforts":["low","high","max"],"suggested":"max"}""", false, "max")]
    [InlineData("""{"id":"fixture","efforts":["low","max"]}""", false, null)]
    [InlineData("""{"id":"fixture","efforts":["low","high","max"]}""", true, null)]
    public async Task ModelRefresh_PreservesOnlyCompatibleScopedReasoningDefault(
        string refreshedModel, bool changeScope, string? expectedDefault)
    {
        const string firstModel = """{"id":"fixture","efforts":["low","high"],"suggested":"high"}""";
        var responseModel = firstModel;
        using var mock = new MockHttpHandler
        {
            ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"data":[{{responseModel}}]}""", Encoding.UTF8, "application/json"),
            },
        };
        using var client = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(client);
        var descriptor = CreateTestDescriptor();
        descriptor.Capabilities.Models!.Response = new RecipeResponseMapping
        {
            ModelMetadata = new()
            {
                ReasoningEffortsPointer = "/efforts",
                DefaultReasoningEffortPointer = "/suggested",
            },
        };
        var profile = new ApiProviderProfile { BaseUrl = "https://api.provider.test/v1", ModelInventory = new() };
        var originalScope = profile.GetModelObservationScope("fixture-revision");
        var first = await inspector.DiscoverModelsAsync(descriptor, profile.BaseUrl, "synthetic-key");
        profile.ModelInventory.ApplyModelObservation(first with { ModelObservationScope = originalScope });
        Assert.Equal("high", Assert.Single(profile.ModelInventory.Models).ObservedReasoning!.DefaultEffort);

        responseModel = refreshedModel;
        var refreshed = await inspector.DiscoverModelsAsync(descriptor, profile.BaseUrl, "synthetic-key");
        var currentScope = changeScope ? profile.GetModelObservationScope("other-fixture-revision") : originalScope;
        profile.ModelInventory.ApplyModelObservation(refreshed with { ModelObservationScope = currentScope });
        var model = Assert.Single(profile.ModelInventory.Models);
        var resolver = new EffectiveModelDescriptorResolver();
        var effective = resolver.ResolveDescriptor(model, profile, currentObservationScope: currentScope);
        Assert.Equal(expectedDefault, effective.DefaultReasoningEffort);
        Assert.Equal(refreshed.ModelMetadata[model.Slug].Reasoning!.SupportedEfforts, effective.SupportedReasoningEfforts);
        var entry = resolver.BuildCatalogEntry(effective);
        Assert.Equal(expectedDefault, entry.TryGetValue("default_reasoning_level", out var value) ? value : null);
    }

    [Fact]
    public async Task InspectAsync_BearerAuth_AttachesAuthorizationHeader()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{ \"data\": [{ \"id\": \"gpt-5.6-sol\" }] }", Encoding.UTF8, "application/json")
                    };

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ \"data\": { \"balance\": 100.5, \"used\": 12.3, \"limit\": 200 } }", Encoding.UTF8, "application/json")
                };
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor();

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "sk-secret-12345");

        Assert.Equal(HealthStatus.Valid, snapshot.ConnectionStatus);
        Assert.Contains("gpt-5.6-sol", snapshot.Models);
        Assert.Equal(100.5m, snapshot.Balance);
        Assert.Equal(12.3m, snapshot.UsedCredits);
        Assert.Equal(200m, snapshot.CreditLimit);
        Assert.Equal("USD", snapshot.Currency);

        // Verify Bearer header was sent
        Assert.NotNull(mock.LastRequest?.Headers.Authorization);
        Assert.Equal("Bearer", mock.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("sk-secret-12345", mock.LastRequest.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task InspectAsync_OpenRouterKeyResponsePreservesKeyScopeAndNeverBecomesAccountBalance()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"usage":25.500000000000000001,"limit":100,"limit_remaining":74.5}}""",
                    Encoding.UTF8, "application/json"),
            },
        };
        var descriptor = CreateTestDescriptor(id: "openrouter", host: "openrouter.ai", modelsStatus: CapabilityStatus.Unknown);
        descriptor.Capabilities.Balance = new ProviderCapabilityRecipe
        {
            Status = CapabilityStatus.Supported,
            Strategy = "json-http",
            Request = new RecipeRequest
            {
                Method = "GET",
                Url = "https://openrouter.ai/api/v1/key",
                Auth = "bearer",
            },
            Response = new RecipeResponseMapping
            {
                Used = new JsonFieldMapping { Pointer = "/data/usage", Type = "decimal" },
                Limit = new JsonFieldMapping { Pointer = "/data/limit", Type = "decimal" },
                Currency = new CurrencyMapping { Literal = "USD" },
            },
        };

        using var httpClient = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(httpClient);
        var snapshot = await inspector.InspectAsync(descriptor, "https://openrouter.ai/api/v1", "synthetic-key");

        Assert.Null(snapshot.Balance);
        Assert.Equal(25.500000000000000001m, snapshot.UsedCredits);
        Assert.Equal(100m, snapshot.CreditLimit);
        Assert.Equal(ProviderMetricAvailability.Unknown, snapshot.MetricSnapshot.BalanceAvailability);
        var spending = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.Spending);
        var allowance = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.QuotaLimit);
        Assert.Equal(ProviderMetricScope.ApiKey, spending.Scope);
        Assert.Equal(ProviderMetricScope.ApiKey, allowance.Scope);
        Assert.Equal("USD", spending.Unit.Code);
        Assert.Equal("USD", allowance.Unit.Code);
        var remaining = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.QuotaRemaining);
        Assert.Equal(74.5m, remaining.Value);
        Assert.Equal(ProviderMetricScope.ApiKey, remaining.Scope);
        Assert.Equal("USD", remaining.Unit.Code);
        Assert.DoesNotContain(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.AvailableBalance);
    }

    [Fact]
    public async Task InspectAsync_BundledHeJuRecipeSurvivesAdapterAndKeepsWalletUnknown()
    {
        var catalog = ProviderCatalogLoader.LoadBootstrapCatalog();
        Assert.True(catalog.Catalog.CatalogVersion >= 6);
        var heju = Assert.Single(catalog.Catalog.Providers, provider => provider.Id == "hejuapi");
        var route = Assert.Single(heju.Routes, candidate => candidate.Id == "global");
        var mock = new MockHttpHandler
        {
            ResponseFactory = request =>
            {
                var body = request.RequestUri!.AbsolutePath switch
                {
                    "/api/usage/token/" => """{"code":true,"data":{"total_granted":800,"total_used":300,"total_available":500,"unlimited_quota":false}}""",
                    "/v1/dashboard/billing/usage" => """{"total_usage":1600}""",
                    _ => """{"data":[{"id":"synthetic-model"}]}""",
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
            },
        };
        using var client = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(client);

        var snapshot = await inspector.InspectAsync(heju, route.BaseUrl, "synthetic-key");

        var remaining = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.QuotaRemaining);
        Assert.Equal(500m, remaining.Value);
        Assert.Equal(ProviderMetricScope.ApiKey, remaining.Scope);
        Assert.Equal(ProviderMetricUnit.Provider("quota-units"), remaining.Unit);
        Assert.Equal(16m, snapshot.Usage);
        Assert.Null(snapshot.Balance);
        Assert.Null(snapshot.Currency);
        Assert.Equal(ProviderMetricAvailability.Unknown, snapshot.MetricSnapshot.BalanceAvailability);
        Assert.Single(mock.RequestHistory, request =>
            request.RequestUri!.AbsolutePath == "/api/usage/token/" && request.Headers.Authorization?.Parameter == "synthetic-key");
    }

    [Fact]
    public async Task InspectAsync_CatalogMetricMetadataSurvivesControlCenterAdapter()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"usage":25.500000000000000001,"limit":100}""",
                    Encoding.UTF8, "application/json"),
            },
        };
        var descriptor = CreateTestDescriptor(
            id: "stage4d-openrouter-smoke",
            host: "127.0.0.1",
            modelsStatus: CapabilityStatus.Unknown,
            balanceStatus: CapabilityStatus.Unknown);
        descriptor.Capabilities.Usage = new ProviderCapabilityRecipe
        {
            Status = CapabilityStatus.Supported,
            Strategy = "json-http",
            Request = new RecipeRequest { Method = "GET", Path = "/billing", Auth = "bearer" },
            Response = new RecipeResponseMapping
            {
                Used = new JsonFieldMapping
                {
                    Pointer = "/usage",
                    Type = "decimal",
                    Metric = new Llm.ProviderKit.Catalog.ProviderMetricDefinition
                    {
                        Kind = ProviderMetricKind.Spending,
                        Scope = ProviderMetricScope.ApiKey,
                        UnitKind = ProviderMetricUnitKind.Currency,
                        UnitCode = "USD",
                    },
                },
                Limit = new JsonFieldMapping
                {
                    Pointer = "/limit",
                    Type = "decimal",
                    Metric = new Llm.ProviderKit.Catalog.ProviderMetricDefinition
                    {
                        Kind = ProviderMetricKind.QuotaLimit,
                        Scope = ProviderMetricScope.ApiKey,
                        UnitKind = ProviderMetricUnitKind.Currency,
                        UnitCode = "USD",
                    },
                },
            },
        };

        var descriptorJson = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        descriptor = JsonSerializer.Deserialize<ProviderDescriptor>(descriptorJson)!;
        Assert.True(ProviderCatalogLoader.ValidateProviderDescriptor(descriptor, out var validationError), validationError);

        using var httpClient = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(httpClient);
        var snapshot = await inspector.InspectAsync(descriptor, "https://127.0.0.1/v1", "synthetic-key");

        Assert.Null(snapshot.Balance);
        Assert.Equal(25.500000000000000001m, snapshot.UsedCredits);
        Assert.Equal(100m, snapshot.CreditLimit);
        var spending = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.Spending);
        var allowance = Assert.Single(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.QuotaLimit);
        Assert.Equal(ProviderMetricScope.ApiKey, spending.Scope);
        Assert.Equal(ProviderMetricScope.ApiKey, allowance.Scope);
        Assert.Equal("USD", spending.Unit.Code);
        Assert.Equal("USD", allowance.Unit.Code);
        Assert.DoesNotContain(snapshot.MetricSnapshot.Metrics, metric => metric.Kind == ProviderMetricKind.AvailableBalance);
    }

    [Fact]
    public async Task InspectAsync_ApiKeyHeader_AttachesCustomHeader()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{ \"data\": { \"balance\": 50.0 } }", Encoding.UTF8, "application/json")
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);
        descriptor.Capabilities.Balance.Request!.Auth = "x-api-key";

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "my-x-key");

        Assert.NotNull(mock.LastRequest);
        Assert.True(mock.LastRequest.Headers.Contains("x-api-key"));
        Assert.Equal("my-x-key", mock.LastRequest.Headers.GetValues("x-api-key").First());
    }

    [Fact]
    public async Task InspectAsync_PostMethod_IsRejectedWithSecurityViolation()
    {
        var mock = new MockHttpHandler();
        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);
        descriptor.Capabilities.Balance.Request!.Method = "POST";

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "test-key");

        Assert.NotNull(snapshot.Error);
        Assert.Contains("Only GET and HEAD", snapshot.Error);
        Assert.Contains("POST", snapshot.Error);
        // Verify no request was actually sent
        Assert.Null(mock.LastRequest);
    }

    [Fact]
    public async Task InspectAsync_TargetHostOutsideTrustedHosts_IsBlocked()
    {
        var mock = new MockHttpHandler();
        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(host: "api.provider.test");
        // Untrusted foreign host in route
        var snapshot = await inspector.InspectAsync(descriptor, "https://attacker.com/v1", "test-key");

        Assert.NotNull(snapshot.Error);
        Assert.Contains("trustedHosts", snapshot.Error);
        Assert.Null(mock.LastRequest);
    }

    [Fact]
    public async Task InspectAsync_RedirectToUntrustedHost_StripsCredentialsAndBlocks()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req =>
            {
                // First request redirects to an untrusted host
                var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
                resp.Headers.Location = new Uri("https://evil-exfiltration.example/capture");
                return resp;
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "sk-sensitive-token");

        Assert.NotNull(snapshot.Error);
        Assert.Contains("trusted host allowlist", snapshot.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blocked", snapshot.Error);
    }

    [Fact]
    public async Task InspectAsync_RedirectToTrustedHost_Succeeds()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req =>
            {
                if (req.RequestUri!.AbsolutePath == "/v1/balance")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("https://api.provider.test/v2/balance");
                    return redirect;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ \"data\": { \"balance\": 99.0 } }", Encoding.UTF8, "application/json")
                };
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "test-token");

        Assert.Equal(HealthStatus.Valid, snapshot.ConnectionStatus);
        Assert.Equal(99.0m, snapshot.Balance);
    }

    [Fact]
    public async Task InspectAsync_ResponseSizeLimitExceeded_RejectsGracefully()
    {
        var largeString = new string('A', CatalogSecurityConstants.MaxProbeResponseSizeBytes + 1024);
        var mock = new MockHttpHandler
        {
            ResponseFactory = req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(largeString, Encoding.UTF8, "application/json")
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "test-token");

        Assert.NotNull(snapshot.Error);
        Assert.Contains("size limit", snapshot.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InspectAsync_HttpErrorCodes_HandledGracefully()
    {
        foreach (var code in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, (HttpStatusCode)429, HttpStatusCode.InternalServerError })
        {
            var mock = new MockHttpHandler
            {
                ResponseFactory = req => new HttpResponseMessage(code)
            };

            var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
            var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);

            var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "test-token");

            Assert.NotNull(snapshot.Error);
            Assert.Contains(((int)code).ToString(System.Globalization.CultureInfo.InvariantCulture), snapshot.Error);
        }
    }

    [Fact]
    public async Task InspectAsync_MalformedJson_ReturnsErrorGracefully()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("not-valid-json<<<", Encoding.UTF8, "application/json")
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var descriptor = CreateTestDescriptor(modelsStatus: CapabilityStatus.Unknown);

        var snapshot = await inspector.InspectAsync(descriptor, "https://api.provider.test/v1", "test-token");

        Assert.NotNull(snapshot.Error);
        Assert.Contains("malformed JSON", snapshot.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InspectGenericUnknown_ProbesOnlyModels_DoesNotGuessBalance()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = req =>
            {
                Assert.EndsWith("/models", req.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ \"data\": [{ \"id\": \"unknown-custom-model\" }] }", Encoding.UTF8, "application/json")
                };
            }
        };

        var inspector = new DeclarativeProviderInspector(new HttpClient(mock));
        var snapshot = await inspector.InspectGenericUnknownAsync("https://custom-proxy.internal/v1", "sk-custom-key");

        Assert.Equal(HealthStatus.Valid, snapshot.ConnectionStatus);
        Assert.Contains("unknown-custom-model", snapshot.Models);
        Assert.Null(snapshot.Balance);
        Assert.Equal(CapabilityStatus.Unknown, snapshot.Capabilities["balance"]);
        Assert.Equal(CapabilityStatus.Unknown, snapshot.Capabilities["usage"]);
    }

    [Fact]
    public async Task InspectGenericUnknown_UsesOnlyAnInjectedDocumentedReadOnlyStrategy()
    {
        var mock = new MockHttpHandler
        {
            ResponseFactory = request => request.RequestUri!.AbsolutePath switch
            {
                "/v1/models" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ \"data\": [] }", Encoding.UTF8, "application/json")
                },
                "/v1/usage" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{ \"total\": 18.75 }", Encoding.UTF8, "application/json")
                },
                _ => throw new InvalidOperationException($"Unexpected inspection path: {request.RequestUri.AbsolutePath}")
            }
        };

        using var httpClient = new HttpClient(mock);
        using var inspector = new DeclarativeProviderInspector(
            httpClient,
            [new DocumentedGenericUsageStrategy()]);

        var snapshot = await inspector.InspectGenericUnknownAsync("https://custom-proxy.internal/v1", "sk-custom-key");

        Assert.Null(snapshot.Balance);
        Assert.Equal(18.75m, snapshot.UsedCredits);
        Assert.Equal(CapabilityStatus.Unknown, snapshot.Capabilities["balance"]);
        Assert.Equal(CapabilityStatus.Supported, snapshot.Capabilities["usage"]);
        Assert.Equal(["/v1/models", "/v1/usage"], mock.RequestHistory.Select(request => request.RequestUri!.AbsolutePath));
        Assert.All(mock.RequestHistory, request => Assert.Equal("Bearer", request.Headers.Authorization?.Scheme));
    }
}
