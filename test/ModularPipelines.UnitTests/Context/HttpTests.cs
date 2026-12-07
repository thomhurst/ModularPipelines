using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Exceptions;
using ModularPipelines.Extensions;
using ModularPipelines.Http;
using ModularPipelines.Logging;
using ModularPipelines.Options;
using ModularPipelines.Secrets;
using ModularPipelines.TestHelpers;
using ModularPipelines.UnitTests.Helpers;
using Moq;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace ModularPipelines.UnitTests.Context;

public partial class HttpTests : TestBase
{
    [Test]
    [Arguments(null, null, 100)]
    [Arguments(null, 140, 140)]
    [Arguments(120, 140, 120)]
    public async Task SendAsync_DefaultClientUsesSelectedHeaderDeadline(
        int? requestSeconds, int? pipelineSeconds, int expectedSeconds)
    {
        var timeProvider = new FakeTimeProvider();
        using var caller = new CancellationTokenSource();
        var handler = new PendingHeadersHandler();
        var pipelineOptions = Microsoft.Extensions.Options.Options.Create(new PipelineOptions
        {
            Http = new PipelineHttpOptions
            {
                Timeout = pipelineSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                Resilience = new HttpResilienceOptions { MaxRetryAttempts = 0 },
            },
        });
        var loggerAccessor = Mock.Of<IModuleLoggerAccessor>();
        var services = new ServiceCollection();
        services.AddSingleton(pipelineOptions);
        services.AddSingleton(loggerAccessor);
        services.AddLoggingHttpClients();
        services.AddHttpClient(HttpClientNames.Default).ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(HttpClientNames.Default);
        await Assert.That(client.Timeout).IsEqualTo(Timeout.InfiniteTimeSpan);

        var http = new ModularPipelines.Http.Http(
            factory, loggerAccessor, Mock.Of<IHttpLogger>(), pipelineOptions, timeProvider);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/headers");
        var send = http.SendAsync(new HttpOptions(request)
        {
            Timeout = requestSeconds is { } timeout ? TimeSpan.FromSeconds(timeout) : null,
        }, caller.Token);

        try
        {
            var transportToken = await handler.Started.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
            timeProvider.Advance(TimeSpan.FromSeconds(expectedSeconds) - TimeSpan.FromMilliseconds(1));
            await Assert.That(transportToken.IsCancellationRequested).IsFalse();

            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.That(transportToken.IsCancellationRequested).IsTrue();
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => send.WaitAsync(TestHostSettings.DefaultTestTimeout));
        }
        finally
        {
            await caller.CancelAsync();
        }
    }

    [Test]
    [Arguments(4_294_967_294L, true)]
    [Arguments(4_294_967_295L, false)]
    public async Task SendAsync_ValidatesRequestTimeoutUpperBound(long milliseconds, bool valid)
    {
        using var handler = new SequenceResponseHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var http = new ModularPipelines.Http.Http(Mock.Of<IHttpClientFactory>(), Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(), Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/timeout");
        var options = new HttpOptions(request) { HttpClient = client, Timeout = TimeSpan.FromMilliseconds(milliseconds) };

        if (valid)
        {
            using var response = await http.SendAsync(options);
            await Assert.That(handler.CallCount).IsEqualTo(1);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => http.SendAsync(options));
            await Assert.That(exception!.ParamName).IsEqualTo("HttpOptions.Timeout");
            await Assert.That(handler.CallCount).IsEqualTo(0);
        }
    }

    [Test]
    public async Task SendAsync_SynchronouslyCopiesResponseContentWithDeadline()
    {
        var bytes = "response body"u8.ToArray();
        using var client = new HttpClient(new ImmediateResponseHandler(new ByteArrayContent(bytes)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            new FakeTimeProvider());
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/synchronous-copy");
        using var response = await http.SendAsync(new HttpOptions(request)
        {
            HttpClient = client,
            Timeout = TimeSpan.FromSeconds(1),
            Logging = HttpLoggingOptions.Silent,
        });
        using var destination = new MemoryStream();

        response.Content.CopyTo(destination, null, CancellationToken.None);

        await Assert.That(destination.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SendAsync_SynchronousContentCopyObservesCancellation(bool expireDeadline, bool cancelDuringCopy)
    {
        var timeout = TimeSpan.FromSeconds(1);
        var timeProvider = new FakeTimeProvider();
        using var copyCancellation = new CancellationTokenSource();

        void CancelCopy()
        {
            if (expireDeadline)
            {
                timeProvider.Advance(timeout);
            }
            else
            {
                copyCancellation.Cancel();
            }
        }

        var observedToken = CancellationToken.None;
        using var client = new HttpClient(new ImmediateResponseHandler(
            new CallbackCopyContent(token =>
            {
                observedToken = token;
                CancelCopy();
            })));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            timeProvider);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/synchronous-copy-cancellation");
        using var response = await http.SendAsync(new HttpOptions(request)
        {
            HttpClient = client,
            Timeout = timeout,
            Logging = HttpLoggingOptions.Silent,
        });

        if (!cancelDuringCopy)
        {
            CancelCopy();
        }

        var exception = Assert.Throws<OperationCanceledException>(
            () => response.Content.CopyTo(Stream.Null, null, copyCancellation.Token));

        await Assert.That(exception!.CancellationToken.IsCancellationRequested).IsTrue();
        await Assert.That(observedToken.IsCancellationRequested).IsEqualTo(cancelDuringCopy);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SendAsync_InterruptsBlockingSynchronousContentCopy(
        bool expireDeadline,
        bool throwIOExceptionWhenDisposed)
    {
        var timeout = TimeSpan.FromSeconds(1);
        var timeProvider = new FakeTimeProvider();
        var contentStream = new BlockingReadStream(throwIOExceptionWhenDisposed);
        using var client = new HttpClient(new ImmediateResponseHandler(new StreamContent(contentStream)));
        using var copyCancellation = new CancellationTokenSource();
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            timeProvider);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/blocked-copy");
        using var response = await http.SendAsync(new HttpOptions(request)
        {
            HttpClient = client,
            Timeout = timeout,
            Logging = HttpLoggingOptions.Silent,
        });
        var copyTask = Task.Run(() => response.Content.CopyTo(Stream.Null, null, copyCancellation.Token));

        try
        {
            await contentStream.ReadStarted.WaitAsync(TestHostSettings.DefaultTestTimeout);
            if (expireDeadline)
            {
                timeProvider.Advance(timeout);
            }
            else
            {
                copyCancellation.Cancel();
            }

            var exception = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await copyTask.WaitAsync(TestHostSettings.DefaultTestTimeout));
            await Assert.That(exception!.CancellationToken.IsCancellationRequested).IsTrue();
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendAsync_InterruptsSynchronousCopyOfStalledHttp11Response(bool expireDeadline)
    {
        var timeout = TimeSpan.FromSeconds(1);
        var timeProvider = new FakeTimeProvider();
        var sendRemainingBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LocalHttpServer.Start(sendRemainingBody: sendRemainingBody.Task);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var copyCancellation = new CancellationTokenSource();
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            timeProvider);
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Uri);
        using var response = await http.SendAsync(new HttpOptions(request)
        {
            HttpClient = client,
            Timeout = timeout,
            Logging = HttpLoggingOptions.Silent,
        }).WaitAsync(TestHostSettings.DefaultTestTimeout);
        using var destination = new FirstWriteStream();
        var copyTask = Task.Run(() => response.Content.CopyTo(destination, null, copyCancellation.Token));

        try
        {
            await destination.WriteStarted.Task.WaitAsync(TestHostSettings.DefaultTestTimeout);
            if (expireDeadline)
            {
                timeProvider.Advance(timeout);
            }
            else
            {
                await copyCancellation.CancelAsync();
            }

            var exception = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await copyTask.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.That(exception!.CancellationToken.IsCancellationRequested).IsTrue();
        }
        finally
        {
            if (!copyTask.IsCompleted)
            {
                sendRemainingBody.TrySetResult();
                await Task.WhenAny(copyTask, Task.Delay(TestHostSettings.DefaultTestTimeout));
            }
        }
    }

    [Test]
    public async Task StatusLogging_DisposesResponseWhenLoggingThrows()
    {
        var failure = new InvalidOperationException("Status logging failed.");
        var logger = new Mock<IHttpLogger>();
        logger.Setup(x => x.PrintStatusCode(HttpStatusCode.OK, It.IsAny<ILogger>())).Throws(failure);
        var content = new TrackingStringContent("response");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var invoker = new HttpMessageInvoker(new StatusCodeLoggingHttpHandler(Mock.Of<IModuleLoggerAccessor>(), logger.Object)
        {
            InnerHandler = new SequenceResponseHandler(response),
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(request, CancellationToken.None));

        await Assert.That(exception).IsSameReferenceAs(failure);
        await Assert.That(content.IsDisposed).IsTrue();
    }

    [Test]
    public async Task StatusLogging_TransfersResponseOwnershipToCaller()
    {
        var logger = new Mock<IHttpLogger>();
        var content = new TrackingStringContent("response");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var invoker = new HttpMessageInvoker(new StatusCodeLoggingHttpHandler(Mock.Of<IModuleLoggerAccessor>(), logger.Object)
        {
            InnerHandler = new SequenceResponseHandler(response),
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test");

        using (var result = await invoker.SendAsync(request, CancellationToken.None))
        {
            await Assert.That(result).IsSameReferenceAs(response);
            await Assert.That(content.IsDisposed).IsFalse();
            logger.Verify(x => x.PrintStatusCode(HttpStatusCode.OK, It.IsAny<ILogger>()), Times.Once);
        }

        await Assert.That(content.IsDisposed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendAsync_PreCanceledTokenDoesNotLogOrSendRequest(bool customClient)
    {
        using var handler = new SequenceResponseHandler(new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(client);
        var logger = new Mock<IHttpLogger>();
        var http = new ModularPipelines.Http.Http(factory.Object, Mock.Of<IModuleLoggerAccessor>(),
            logger.Object, Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/token")
        {
            Content = new StringContent("unregistered-secret"),
        };
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => http.SendAsync(
            new HttpOptions(request) { HttpClient = customClient ? client : null }, cancellation.Token));

        await Assert.That(exception!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(handler.CallCount).IsEqualTo(0);
        logger.VerifyNoOtherCalls();
        factory.Verify(x => x.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, false, false)]
    [Arguments(HttpStatusCode.NotFound, false, true)]
    [Arguments(HttpStatusCode.NotFound, true, false)]
    [Arguments(HttpStatusCode.NotFound, true, true)]
    [Arguments(HttpStatusCode.InternalServerError, false, false)]
    [Arguments(HttpStatusCode.InternalServerError, false, true)]
    [Arguments(HttpStatusCode.InternalServerError, true, false)]
    [Arguments(HttpStatusCode.InternalServerError, true, true)]
    public async Task SendAsync_FailureStatus_ThrowsUnlessExplicitlyDisabled(HttpStatusCode status, bool optOut, bool customClient)
    {
        using var client = new HttpClient(new ImmediateResponseHandler(new StringContent("failure details"), status));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(client);
        var http = new ModularPipelines.Http.Http(factory.Object, Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(), Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/failure");
        var options = new HttpOptions(request) { HttpClient = customClient ? client : null };

        if (optOut)
        {
            using var response = await http.SendAsync(options with { ThrowOnNonSuccessStatusCode = false });
            await Assert.That(response.StatusCode).IsEqualTo(status);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("failure details");
        }
        else
        {
            var exception = await Assert.ThrowsAsync<PipelineHttpResponseException>(() => http.SendAsync(options));
            await Assert.That(exception!.StatusCode).IsEqualTo(status);
            await Assert.That(exception.ResponseContent).IsEqualTo("failure details");
        }
    }

    [Test]
    [Arguments("string")]
    [Arguments("uri")]
    [Arguments("request")]
    public async Task SendAsync_ImplicitOptions_ThrowOnFailure(string input)
    {
        using var client = new HttpClient(new ImmediateResponseHandler(new StringContent("not found"), HttpStatusCode.NotFound));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(client);
        var http = new ModularPipelines.Http.Http(factory.Object, Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(), Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/missing");
        HttpOptions options = input switch
        {
            "string" => "https://example.test/missing",
            "uri" => new Uri("https://example.test/missing"),
            _ => request,
        };

        await Assert.ThrowsAsync<PipelineHttpResponseException>(() => http.SendAsync(options));
    }

    private static HttpLoggingOptions RequestOnly { get; } = new()
    {
        ShowRequestBody = true,
        ShowResponse = false,
        ShowStatusCode = false,
        ShowDuration = false,
    };

    private static HttpLoggingOptions ResponseOnly { get; } = new()
    {
        ShowResponseBody = true,
        ShowRequest = false,
        ShowStatusCode = false,
        ShowDuration = false,
    };

    [Test]
    public async Task SendAsync_ReturnsAfterHeadersWithoutBufferingResponseBody()
    {
        var content = new BlockingHttpContent();
        var handler = new ImmediateResponseHandler(content);
        using var httpClient = new HttpClient(handler);
        var result = await GetService<IHttpContext>(_ => { });
        var sendTask = result.T.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/large-file"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
        });

        await handler.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        HttpResponseMessage? response = null;
        try
        {
            response = await sendTask.WaitAsync(TestHostSettings.DefaultTestTimeout);
        }
        finally
        {
            content.Release();
            response ??= await sendTask;
            response.Dispose();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SendAsync_ConfiguredTimeoutCancelsStreamedBody(bool useRequestTimeout)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream();
        using var httpClient = new HttpClient(new ImmediateResponseHandler(new StreamContent(contentStream)));
        var result = await GetServiceWithPipelineConfiguration<IHttpContext>(builder =>
            builder.ConfigureOptions(options => options with
            {
                Http = options.Http with
                {
                    Timeout = useRequestTimeout ? null : timeout,
                },
            }));
        using var response = await result.T.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/stalled-body"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = useRequestTimeout ? timeout : null,
        });
        try
        {
            // A slow runner can reach the timeout before the body stream opens; either step must cancel.
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                var stream = await response.Content.ReadAsStreamAsync();
                await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TestHostSettings.DefaultTestTimeout);
            });
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SendAsync_HttpClientTimeoutCancelsStreamedBody(bool useCustomClient)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream();
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)))
        {
            Timeout = timeout,
        };
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);
        var http = new ModularPipelines.Http.Http(
            httpClientFactory.Object,
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/client-timeout"))
        {
            HttpClient = useCustomClient ? httpClient : null,
            Logging = HttpLoggingOptions.Silent,
        });
        try
        {
            // A slow runner can reach the timeout before the body stream opens; either step must cancel.
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                var stream = response.Content.ReadAsStream();
                await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TestHostSettings.DefaultTestTimeout);
            });
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    public async Task SendAsync_InfiniteTimeoutRetainsCallerCancellationForStreamedBody()
    {
        var contentStream = new BlockingReadStream();
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var cancellationTokenSource = new CancellationTokenSource();
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/caller-cancellation"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
        }, cancellationTokenSource.Token);
        var stream = response.Content.ReadAsStream();
        var readTask = stream.ReadAsync(new byte[1]).AsTask();

        cancellationTokenSource.Cancel();

        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await readTask.WaitAsync(TestHostSettings.DefaultTestTimeout));
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SendAsync_NormalizesAsyncStreamFailureAfterTimeout(
        bool throwIOExceptionWhenDisposed)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream(
            throwIOExceptionWhenDisposed,
            ignoreAsyncCancellation: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/async-timeout"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = timeout,
        });
        try
        {
            // A slow runner can reach the timeout before the body stream opens; either step must cancel.
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                var stream = response.Content.ReadAsStream();
                await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TestHostSettings.DefaultTestTimeout);
            });
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SendAsync_NormalizesAsyncStreamFailureAfterPerReadCancellation(
        bool throwIOExceptionWhenDisposed)
    {
        var contentStream = new BlockingReadStream(
            throwIOExceptionWhenDisposed,
            ignoreAsyncCancellation: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/read-cancellation"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = TimeSpan.FromMinutes(1),
        });
        var stream = response.Content.ReadAsStream();
        using var cancellationTokenSource = new CancellationTokenSource();
        var readTask = stream
            .ReadAsync(new byte[1], cancellationTokenSource.Token)
            .AsTask();

        await contentStream.ReadStarted.WaitAsync(TestHostSettings.DefaultTestTimeout);
        cancellationTokenSource.Cancel();

        try
        {
            var exception = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await readTask.WaitAsync(TestHostSettings.DefaultTestTimeout));
            await Assert.That(exception!.CancellationToken.IsCancellationRequested).IsTrue();
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendAsync_DoesNotTreatCancellationAsSuccessfulEndOfStream(
        bool useBufferedCopy)
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        var contentStream = new BlockingReadStream(
            ignoreAsyncCancellation: true,
            returnEofWhenDisposed: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/canceled-eof"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = TimeSpan.FromMinutes(1),
        }, cancellationTokenSource.Token);

        Task readTask;
        if (useBufferedCopy)
        {
            readTask = response.Content.ReadAsStringAsync();
        }
        else
        {
            var stream = await response.Content.ReadAsStreamAsync();
            readTask = stream.ReadAsync(new byte[1]).AsTask();
        }

        await contentStream.ReadStarted.WaitAsync(TestHostSettings.DefaultTestTimeout);
        await cancellationTokenSource.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await readTask.WaitAsync(TestHostSettings.DefaultTestTimeout));
    }

    [Test]
    public async Task SendAsync_CancelsLegacyResponseLogger()
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream(ignoreAsyncCancellation: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            new LegacyBodyLogger(logRequest: false),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await http.SendAsync(new HttpOptions(
                    new HttpRequestMessage(HttpMethod.Get, "https://example.test/legacy-logger"))
            {
                HttpClient = httpClient,
                Logging = ResponseOnly,
                Timeout = timeout,
            })
                .WaitAsync(TestHostSettings.DefaultTestTimeout));
    }

    [Test]
    public async Task SendAsync_CancelsLegacyRequestLogger()
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream(ignoreAsyncCancellation: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StringContent("response")));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            new LegacyBodyLogger(logRequest: true),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://example.test/legacy-request-logger")
        {
            Content = new StreamContent(contentStream),
        };

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await http.SendAsync(new HttpOptions(request)
            {
                HttpClient = httpClient,
                Logging = RequestOnly,
                Timeout = timeout,
            })
                .WaitAsync(TestHostSettings.DefaultTestTimeout));
    }

    [Test]
    [Arguments(true, true, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, false, false)]
    [Arguments(true, false, true)]
    [Arguments(false, false, true)]
    public async Task SendAsync_ConfiguredTimeoutInterruptsSynchronousBodyRead(
        bool useCopyTo,
        bool throwIOExceptionWhenDisposed,
        bool returnEofWhenDisposed)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var timeProvider = new FakeTimeProvider();
        var contentStream = new BlockingReadStream(
            throwIOExceptionWhenDisposed,
            returnEofWhenDisposed: returnEofWhenDisposed);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            timeProvider);
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/synchronous-read"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = timeout,
        });
        var stream = await response.Content.ReadAsStreamAsync();
        var readTask = Task.Run(() =>
        {
            if (useCopyTo)
            {
                stream.CopyTo(Stream.Null);
            }
            else
            {
                stream.ReadExactly(new byte[1]);
            }
        });

        try
        {
            await contentStream.ReadStarted.WaitAsync(TestHostSettings.DefaultTestTimeout);
            timeProvider.Advance(timeout);
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await readTask.WaitAsync(TestHostSettings.DefaultTestTimeout));
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    public async Task SendAsync_CustomClientLogsRawContentBeforeApplyingBodyTimeout()
    {
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(new MemoryStream([1, 2, 3]))))
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        Type? loggedContentType = null;
        var httpLogger = new Mock<IHttpLogger>();
        httpLogger
            .Setup(x => x.PrintResponse(
                It.IsAny<HttpResponseMessage>(),
                It.IsAny<ILogger>(),
                It.IsAny<HttpLoggingOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<HttpResponseMessage, ILogger, HttpLoggingOptions, CancellationToken>(
                (response, _, _, _) => loggedContentType = response.Content.GetType())
            .Returns(Task.CompletedTask);
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            httpLogger.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/binary"))
        {
            HttpClient = httpClient,
            Logging = ResponseOnly,
        });

        using (Assert.Multiple())
        {
            await Assert.That(loggedContentType).IsEqualTo(typeof(StreamContent));
            await Assert.That(response.Content).IsTypeOf<TimeoutHttpContent>();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendAsync_UsesPerRequestThenPipelineThenFallbackLogging(bool pipelineLogging)
    {
        var observedOptions = new List<HttpLoggingOptions>();
        var httpLogger = new Mock<IHttpLogger>();
        httpLogger
            .Setup(x => x.PrintRequest(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<ILogger>(),
                It.IsAny<HttpLoggingOptions>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Uri?>()))
            .Callback<HttpRequestMessage, ILogger, HttpLoggingOptions, CancellationToken, Uri?>(
                (_, _, options, _, _) => observedOptions.Add(options))
            .Returns(Task.CompletedTask);
        httpLogger
            .Setup(x => x.PrintResponse(
                It.IsAny<HttpResponseMessage>(),
                It.IsAny<ILogger>(),
                It.IsAny<HttpLoggingOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor.SetupGet(x => x.Logger).Returns(Mock.Of<ILogger>());
        using var httpClient = new HttpClient(new SequenceResponseHandler(
            new HttpResponseMessage(HttpStatusCode.OK),
            new HttpResponseMessage(HttpStatusCode.OK),
            new HttpResponseMessage(HttpStatusCode.OK)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            moduleLoggerAccessor.Object,
            httpLogger.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Http = new PipelineHttpOptions
                {
                    Logging = pipelineLogging ? HttpLoggingOptions.Headers : null,
                },
            }));

        using var perRequestResponse = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/per-request"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Minimal,
            FallbackLogging = HttpLoggingOptions.Diagnostic,
        });
        using var fallbackResponse = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/fallback"))
        {
            HttpClient = httpClient,
            FallbackLogging = HttpLoggingOptions.Silent,
        });
        using var pipelineDefaultResponse = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/pipeline-default"))
        {
            HttpClient = httpClient,
        });

        using (Assert.Multiple())
        {
            await Assert.That(observedOptions[0]).IsSameReferenceAs(HttpLoggingOptions.Minimal);
            await Assert.That(observedOptions[1]).IsSameReferenceAs(pipelineLogging ? HttpLoggingOptions.Headers : HttpLoggingOptions.Silent);
            await Assert.That(observedOptions[2]).IsSameReferenceAs(pipelineLogging ? HttpLoggingOptions.Headers : HttpLoggingOptions.Default);
        }
    }

    [Test]
    [Arguments(4096, false)]
    [Arguments(0, false)]
    [Arguments(0, true)]
    public async Task SendAsync_CustomClientTimeoutInterruptsNonCooperativeResponseLogging(
        int maxBodySizeToLog,
        bool returnEofWhenDisposed)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream(
            ignoreAsyncCancellation: true,
            returnEofWhenDisposed: returnEofWhenDisposed);
        var content = new StreamContent(contentStream);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using var httpClient = new HttpClient(new ImmediateResponseHandler(content));
        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor
            .Setup(x => x.Logger)
            .Returns(Mock.Of<ILogger>());
        var httpLogger = new HttpLogger(
            Mock.Of<IHttpRequestFormatter>(),
            new HttpResponseFormatter(
                Mock.Of<ISecretObfuscator>(),
                Mock.Of<ISecretProvider>(),
                Microsoft.Extensions.Options.Options.Create(new SecretMaskingOptions())));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            moduleLoggerAccessor.Object,
            httpLogger,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await http.SendAsync(new HttpOptions(
                    new HttpRequestMessage(HttpMethod.Get, "https://example.test/stalled-custom-log-body"))
            {
                HttpClient = httpClient,
                Logging = ResponseOnly with
                {
                    MaxBodySizeToLog = maxBodySizeToLog,
                },
                Timeout = timeout,
            })
                .WaitAsync(TestHostSettings.DefaultTestTimeout));
    }

    [Test]
    public async Task SendAsync_ConfiguredTimeoutInterruptsBufferedBodyCopy()
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream(ignoreAsyncCancellation: true);
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(new StreamContent(contentStream)));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/buffered-timeout"))
        {
            HttpClient = httpClient,
            Logging = HttpLoggingOptions.Silent,
            Timeout = timeout,
        });

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await response.Content.ReadAsStringAsync().WaitAsync(TestHostSettings.DefaultTestTimeout));
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task SendAsync_PreservesCancellationWhileReadingErrorContent(
        bool useCustomClient,
        bool useConfiguredTimeout)
    {
        var contentStream = new BlockingReadStream();
        using var httpClient = new HttpClient(
            new ImmediateResponseHandler(
                new StreamContent(contentStream),
                HttpStatusCode.InternalServerError))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);
        var http = new ModularPipelines.Http.Http(
            httpClientFactory.Object,
            Mock.Of<IModuleLoggerAccessor>(),
            Mock.Of<IHttpLogger>(),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.CancelAfter(TimeSpan.FromMilliseconds(100));

        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await http.SendAsync(new HttpOptions(
                        new HttpRequestMessage(HttpMethod.Get, "https://example.test/stalled-error-body"))
                {
                    HttpClient = useCustomClient ? httpClient : null,
                    Logging = HttpLoggingOptions.Silent,
                    ThrowOnNonSuccessStatusCode = true,
                    Timeout = useConfiguredTimeout ? TimeSpan.FromMilliseconds(100) : null,
                },
                    useConfiguredTimeout ? CancellationToken.None : cancellationTokenSource.Token)
                    .WaitAsync(TestHostSettings.DefaultTestTimeout));
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    public async Task SendAsync_CustomClientKeepsTimeoutOutsideLoggedReplayContent()
    {
        var timeProvider = new FakeTimeProvider();
        var timeout = TimeSpan.FromMilliseconds(100);
        var content = new StreamContent(
            new MemoryStream("response body"u8.ToArray()));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using var httpClient = new HttpClient(new ImmediateResponseHandler(content));
        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor
            .Setup(x => x.Logger)
            .Returns(Mock.Of<ILogger>());
        var httpLogger = new HttpLogger(
            Mock.Of<IHttpRequestFormatter>(),
            new HttpResponseFormatter(
                Mock.Of<ISecretObfuscator>(),
                Mock.Of<ISecretProvider>(),
                Microsoft.Extensions.Options.Options.Create(new SecretMaskingOptions())));
        var http = new ModularPipelines.Http.Http(
            Mock.Of<IHttpClientFactory>(),
            moduleLoggerAccessor.Object,
            httpLogger,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            timeProvider);
        using var response = await http.SendAsync(new HttpOptions(
            new HttpRequestMessage(HttpMethod.Get, "https://example.test/logged-timeout"))
        {
            HttpClient = httpClient,
            Logging = ResponseOnly,
            Timeout = timeout,
        });

        var stream = await response.Content.ReadAsStreamAsync();
        timeProvider.Advance(timeout - TimeSpan.FromMilliseconds(1));
#pragma warning disable CA2022 // Zero-byte read probes timeout cancellation without consuming replay content.
        await Assert.That(stream.Read([])).IsEqualTo(0);
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(() => stream.Read([])).Throws<OperationCanceledException>();
#pragma warning restore CA2022
    }

    [Test]
    public async Task SendAsync_ConfiguredTimeoutCancelsFactoryResponseLogging()
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        var contentStream = new BlockingReadStream();
        var content = new StreamContent(contentStream);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");

        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor
            .Setup(x => x.Logger)
            .Returns(Mock.Of<ILogger>());
        var httpLogger = new HttpLogger(
            Mock.Of<IHttpRequestFormatter>(),
            new HttpResponseFormatter(
                Mock.Of<ISecretObfuscator>(),
                Mock.Of<ISecretProvider>(),
                Microsoft.Extensions.Options.Options.Create(new SecretMaskingOptions())));
        using var httpClient = new HttpClient(new ImmediateResponseHandler(content));
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);
        var http = new ModularPipelines.Http.Http(
            httpClientFactory.Object,
            moduleLoggerAccessor.Object,
            httpLogger,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await http.SendAsync(new HttpOptions(
                        new HttpRequestMessage(HttpMethod.Get, "https://example.test/stalled-log-body"))
                {
                    Logging = ResponseOnly,
                    Timeout = timeout,
                })
                    .WaitAsync(TestHostSettings.DefaultTestTimeout));
        }
        finally
        {
            contentStream.Release();
        }
    }

    [Test]
    public async Task ResilienceHandler_DisposesRetryableResponseBeforeNextAttempt()
    {
        var retryContent = new TrackingStringContent("retry");
        var innerHandler = new SequenceResponseHandler(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = retryContent,
            },
            new HttpResponseMessage(HttpStatusCode.OK));
        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor
            .Setup(x => x.Logger)
            .Returns(Mock.Of<ILogger>());
        using var handler = new ResilienceHttpHandler(
            moduleLoggerAccessor.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Http = new PipelineHttpOptions
                {
                    Resilience = new HttpResilienceOptions
                    {
                        MaxRetryAttempts = 1,
                        InitialDelay = TimeSpan.Zero,
                        JitterFactor = 0,
                    },
                },
            }))
        {
            InnerHandler = innerHandler,
        };
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.test/retry");
        using var response = await invoker.SendAsync(request, CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(innerHandler.CallCount).IsEqualTo(2);
            await Assert.That(retryContent.IsDisposed).IsTrue();
        }
    }

    [Test]
    public async Task ResilienceHandler_PreservesContentHeadersAcrossAttempts()
    {
        var innerHandler = new SequenceResponseHandler(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            new HttpResponseMessage(HttpStatusCode.OK));
        var moduleLoggerAccessor = new Mock<IModuleLoggerAccessor>();
        moduleLoggerAccessor
            .Setup(x => x.Logger)
            .Returns(Mock.Of<ILogger>());
        using var handler = new ResilienceHttpHandler(
            moduleLoggerAccessor.Object,
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions
            {
                Http = new PipelineHttpOptions
                {
                    Resilience = new HttpResilienceOptions
                    {
                        MaxRetryAttempts = 1,
                        InitialDelay = TimeSpan.Zero,
                        JitterFactor = 0,
                    },
                },
            }))
        {
            InnerHandler = innerHandler,
        };
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/upload")
        {
            Content = new ByteArrayContent([1, 2, 3]),
        };
        request.Options.Set(HttpResilienceOptions.RetryEnabled, true);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = "artifact.bin",
        };
        request.Content.Headers.ContentEncoding.Add("gzip");
        request.Content.Headers.ContentLanguage.Add("en-GB");
        request.Content.Headers.ContentMD5 = [1, 2, 3, 4];
        request.Content.Headers.TryAddWithoutValidation("X-Content-Metadata", ["first", "second"]);
        var expectedHeaders = SnapshotContentHeaders(request);

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        using (Assert.Multiple())
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(innerHandler.ContentHeaderSnapshots).Count().IsEqualTo(2);
            await Assert.That(innerHandler.ContentHeaderSnapshots[0]).IsEquivalentTo(expectedHeaders);
            await Assert.That(innerHandler.ContentHeaderSnapshots[1]).IsEquivalentTo(expectedHeaders);
        }
    }

    [Test]
    public async Task PublicApi_DoesNotExposeRawHttpClients()
    {
        var rawClientMembers = typeof(IHttpContext)
            .GetMembers()
            .Where(member => member switch
            {
                PropertyInfo property => property.PropertyType == typeof(HttpClient),
                MethodInfo method => method.ReturnType == typeof(HttpClient),
                _ => false,
            })
            .Select(member => member.Name);

        await Assert.That(rawClientMembers).IsEmpty();
    }

    [Test]
    public async Task Can_Send_Request_With_String_To_Request_Implicit_Conversion()
    {
        await using var server = LocalHttpServer.Start();
        var (http, _) = await GetService<IHttpContext>(_ => { });

        await http.SendAsync(server.Uri);
    }

    [Test]
    public async Task When_Log_Request_False_Then_Do_Not_Log_Request()
    {
        await using var server = LocalHttpServer.Start();
        var messages = new ConcurrentQueue<string>();

        var (http, host) = await GetService<IHttpContext>(collection =>
        {
            collection.AddLogging(builder =>
            {
                collection.Configure<LoggerFilterOptions>(options => options.MinLevel = LogLevel.Information);
                builder.AddProvider(new RecordingLoggerProvider(messages));
            });
        });

        await http.SendAsync(new HttpOptions(new HttpRequestMessage(HttpMethod.Get, server.Uri))
        {
            ThrowOnNonSuccessStatusCode = false,
            Logging = ResponseOnly,
        });

        await host.DisposeAsync();

        var log = string.Join(Environment.NewLine, messages);
        await Assert.That(log).DoesNotContain("HTTP Request:");
        await Assert.That(log).DoesNotContain($"GET {server.Uri} HTTP/1.1");
        await Assert.That(log).Contains("HTTP Response:");
        await Assert.That(log).Contains("Server: LocalHttpServer");
    }

    [Test]
    public async Task When_Log_Response_False_Then_Do_Not_Log_Response()
    {
        await using var server = LocalHttpServer.Start();
        var messages = new ConcurrentQueue<string>();

        var (http, host) = await GetService<IHttpContext>(collection =>
        {
            collection.AddLogging(builder =>
            {
                collection.Configure<LoggerFilterOptions>(options => options.MinLevel = LogLevel.Information);
                builder.AddProvider(new RecordingLoggerProvider(messages));
            });
        });

        await http.SendAsync(new HttpOptions(new HttpRequestMessage(HttpMethod.Get, server.Uri))
        {
            ThrowOnNonSuccessStatusCode = false,
            Logging = RequestOnly,
        });

        await host.DisposeAsync();

        var log = string.Join(Environment.NewLine, messages);
        await Assert.That(log).Contains("HTTP Request:");
        await Assert.That(log).Contains($"GET {server.Uri} HTTP/1.1");
        await Assert.That(log).DoesNotContain("HTTP Response:");
        await Assert.That(log).DoesNotContain("Server: LocalHttpServer");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Assert_SendAsync_Logs_As_Expected(bool customHttpClient)
    {
        await using var server = LocalHttpServer.Start();
        var messages = new ConcurrentQueue<string>();

        var (http, host) = await GetService<IHttpContext>(collection =>
        {
            collection.AddLogging(builder =>
            {
                collection.Configure<LoggerFilterOptions>(options => options.MinLevel = LogLevel.Information);
                builder.AddProvider(new RecordingLoggerProvider(messages));
            });
        });

        if (!customHttpClient)
        {
            await http.SendAsync(server.Uri);
        }
        else
        {
            await http.SendAsync(new HttpOptions(new HttpRequestMessage(HttpMethod.Get, server.Uri))
            {
                ThrowOnNonSuccessStatusCode = false,
                HttpClient = new HttpClient()
            });
        }

        await host.DisposeAsync();

        var log = string.Join(Environment.NewLine, messages);
        await Assert.That(log).Contains("HTTP Request:");
        await Assert.That(log).Contains($"GET {server.Uri} HTTP/1.1");
        await Assert.That(log).Contains("HTTP Response:");
        await Assert.That(log).Contains("Headers");
        await Assert.That(log).Contains("Server: LocalHttpServer");
        await Assert.That(log).DoesNotContain("Body");
        await Assert.That(log).Contains("Duration:");
        await Assert.That(log).Contains("HTTP Status:");

        var logEntries = messages.ToList();

        var indexOfRequest = logEntries.FindIndex(x => x.Contains("HTTP Request:"));
        var indexOfStatusCode = logEntries.FindIndex(x => x.Contains("HTTP Status:"));
        var indexOfDuration = logEntries.FindIndex(x => x.Contains("Duration:"));
        var indexOfResponse = logEntries.FindIndex(x => x.Contains("HTTP Response:"));

        using (Assert.Multiple())
        {
            await Assert.That(indexOfRequest).IsLessThan(indexOfStatusCode);
            await Assert.That(indexOfStatusCode).IsLessThan(indexOfDuration);
            await Assert.That(indexOfDuration).IsLessThan(indexOfResponse);
        }
    }

    [Test]
    [Arguments("https://hooks.slack.com/", "services/team/channel/webhook-secret")]
    [Arguments("https://hooks.slack-gov.com/", "services/team/channel/webhook-secret")]
    [Arguments("https://webhook.office.com/", "webhookb2/webhook-secret/IncomingWebhook/key")]
    [Arguments("https://tenant.webhook.office.com/", "webhookb2/webhook-secret/IncomingWebhook/key")]
    [Arguments("https://outlook.office.com/", "webhook/webhook-secret/IncomingWebhook/key")]
    [Arguments("https://outlook.office365.com/", "webhook/webhook-secret/IncomingWebhook/key")]
    [Arguments("https://hooks.slack.com/services/team/", "channel/webhook-secret")]
    [Arguments("https://outlook.office.com/webhook/webhook-secret/", "IncomingWebhook/key")]
    [Arguments("https://hooks.slack.com/ignored/", "/services/team/channel/webhook-secret")]
    [Arguments("https://outlook.office.com/ignored/", "/webhook/webhook-secret/IncomingWebhook/key")]
    [Arguments("https://hooks.slack.com/services/team/channel/webhook-secret", null)]
    public async Task SendAsync_Redacts_Webhook_Paths_Resolved_From_BaseAddress(string baseAddress, string? requestUri)
    {
        var log = await SendWithBaseAddressAndCaptureLogs(baseAddress, requestUri);

        await Assert.That(log).Contains($"POST https://{new Uri(baseAddress).Host}/{ModularPipelines.Constants.LoggingConstants.SecretMask} HTTP/1.1");
        await Assert.That(log).DoesNotContain("webhook-secret");
        await Assert.That(log).DoesNotContain("IncomingWebhook");
    }

    [Test]
    [Arguments("https://example.test/base/", "path?custom_credential=custom-secret&token=default-secret&keep=yes", "path?custom_credential=**********&token=**********&keep=yes")]
    [Arguments("https://outlook.office.com/webhook/private/", "/mail/public", "/mail/public")]
    [Arguments("https://hooks.slack.com/", "https://example.test/public", "https://example.test/public")]
    [Arguments("https://example.test/", "//hooks.slack.com/services/webhook-secret", "//hooks.slack.com/**********")]
    [Arguments("https://hooks.slack.com/", "//example.test/public", "//example.test/public")]
    public async Task SendAsync_Preserves_Uri_Display_With_BaseAddress(string baseAddress, string requestUri, string expectedDisplay)
    {
        var log = await SendWithBaseAddressAndCaptureLogs(baseAddress, requestUri, new HttpLoggingOptions
        {
            SensitiveQueryParameterNames = [.. HttpLoggingOptions.Default.SensitiveQueryParameterNames, "custom_credential"],
        });

        await Assert.That(log).Contains($"POST {expectedDisplay} HTTP/1.1");
        await Assert.That(log).DoesNotContain("custom-secret");
        await Assert.That(log).DoesNotContain("default-secret");
        await Assert.That(log).DoesNotContain("webhook-secret");
    }

    private async Task<string> SendWithBaseAddressAndCaptureLogs(string baseAddress, string? requestUri, HttpLoggingOptions? logging = null)
    {
        var messages = new ConcurrentQueue<string>();
        using var handler = new RecordingRequestHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri(baseAddress) };
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        var expectedDestination = request.RequestUri is null ? client.BaseAddress : new Uri(client.BaseAddress, request.RequestUri);
        var (http, host) = await GetService<IHttpContext>(collection =>
        {
            collection.AddLogging(builder =>
            {
                collection.Configure<LoggerFilterOptions>(options => options.MinLevel = LogLevel.Information);
                builder.AddProvider(new RecordingLoggerProvider(messages));
            });
        });

        await using (host)
        {
            using var response = await http.SendAsync(new HttpOptions(request) { HttpClient = client, Logging = logging });
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(handler.RequestUri).IsEqualTo(expectedDestination);
            await Assert.That(handler.Request).IsSameReferenceAs(request);
        }

        return string.Join(Environment.NewLine, messages);
    }

    private sealed class PendingHeadersHandler : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class RecordingRequestHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
        }
    }

    // Capture synchronously at the provider boundary: the file provider's bounded
    // disposal wait does not guarantee that queued entries reach disk under load.
    private sealed class RecordingLoggerProvider(ConcurrentQueue<string> messages) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            messages.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }

    private static string[] SnapshotContentHeaders(HttpRequestMessage request) =>
        request.Content?.Headers
            .Where(static header => !header.Key.Equals(
                "Content-Length",
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(static header => header.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static header => $"{header.Key}:{string.Join("|", header.Value)}")
            .ToArray()
        ?? [];

    private sealed class ImmediateResponseHandler(
        HttpContent content,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public TaskCompletionSource RequestReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestReceived.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = content,
                RequestMessage = request,
            });
        }
    }

    private sealed class FirstWriteStream : MemoryStream
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            WriteStarted.TrySetResult();
        }
    }

    private sealed class CallbackCopyContent(Action<CancellationToken> onCopy) : ByteArrayContent([])
    {
        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            onCopy(cancellationToken);
        }
    }

    private sealed class BlockingHttpContent : HttpContent
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context)
        {
            await _release.Task;
            await stream.WriteAsync("response body"u8.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingReadStream(
        bool throwIOExceptionWhenDisposed = false,
        bool ignoreAsyncCancellation = false,
        bool returnEofWhenDisposed = false,
        Exception? disposalException = null) : Stream
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _readStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _synchronousRelease = new();
        private bool _isDisposed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public Task ReadStarted => _readStarted.Task;

        public void Release()
        {
            _release.TrySetResult();
            _synchronousRelease.Set();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return WaitForSynchronousRead();
        }

        public override int Read(Span<byte> buffer)
        {
            return WaitForSynchronousRead();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            if (ignoreAsyncCancellation)
            {
                await _release.Task;
                if (!returnEofWhenDisposed)
                {
                    ThrowIfDisposed();
                }
            }
            else
            {
                await _release.Task.WaitAsync(cancellationToken);
            }

            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _isDisposed = true;
                Release();
            }

            base.Dispose(disposing);
        }

        private int WaitForSynchronousRead()
        {
            _readStarted.TrySetResult();
            _synchronousRelease.Wait();
            if (!returnEofWhenDisposed)
            {
                ThrowIfDisposed();
            }

            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
            {
                if (disposalException is not null)
                {
                    throw disposalException;
                }

                throw throwIOExceptionWhenDisposed
                    ? new IOException("The stream was interrupted.")
                    : new ObjectDisposedException(nameof(BlockingReadStream));
            }
        }
    }

    private sealed class LegacyBodyLogger(bool logRequest) : IHttpLogger
    {
        public Task? BodyTask { get; private set; }

        public Task PrintRequest(HttpRequestMessage request, ILogger logger)
        {
            return logRequest
                ? BodyTask = request.Content!.ReadAsStringAsync()
                : Task.CompletedTask;
        }

        public Task PrintRequest(
            HttpRequestMessage request,
            ILogger logger,
            HttpLoggingOptions options)
        {
            return logRequest
                ? BodyTask = request.Content!.ReadAsStringAsync()
                : Task.CompletedTask;
        }

        public Task PrintResponse(HttpResponseMessage response, ILogger logger)
        {
            return logRequest
                ? Task.CompletedTask
                : BodyTask = response.Content.ReadAsStringAsync();
        }

        public Task PrintResponse(
            HttpResponseMessage response,
            ILogger logger,
            HttpLoggingOptions options)
        {
            return logRequest
                ? Task.CompletedTask
                : BodyTask = response.Content.ReadAsStringAsync();
        }

        public void PrintStatusCode(HttpStatusCode? httpStatusCode, ILogger logger)
        {
        }

        public void PrintDuration(TimeSpan duration, ILogger logger)
        {
        }
    }

    private sealed class SequenceResponseHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        public List<string[]> ContentHeaderSnapshots { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ContentHeaderSnapshots.Add(SnapshotContentHeaders(request));
            return Task.FromResult(responses[CallCount++]);
        }
    }

    private sealed class TrackingStringContent(string content) : StringContent(content)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
