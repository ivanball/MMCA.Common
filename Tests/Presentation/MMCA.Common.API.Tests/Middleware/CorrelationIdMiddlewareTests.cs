using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using MMCA.Common.API.Middleware;
using MMCA.Common.Application.Interfaces;
using Moq;

namespace MMCA.Common.API.Tests.Middleware;

public sealed class CorrelationIdMiddlewareTests
{
    // ── Generates ID when none provided ──
    [Fact]
    public async Task InvokeAsync_NoHeader_GeneratesCorrelationId()
    {
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);

        var sut = new CorrelationIdMiddleware(_ => Task.CompletedTask);
        var httpContext = new DefaultHttpContext();

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        capturedId.Should().NotBeNullOrWhiteSpace();
        correlationContext.Verify(x => x.SetCorrelationId(It.IsAny<string>()), Times.Once);
    }

    // ── Uses existing header value ──
    [Fact]
    public async Task InvokeAsync_WithHeader_UsesExistingCorrelationId()
    {
        const string expectedId = "my-custom-correlation-id";
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);

        var sut = new CorrelationIdMiddleware(_ => Task.CompletedTask);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[CorrelationIdMiddleware.HeaderName] = expectedId;

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        capturedId.Should().Be(expectedId);
    }

    // L130: Kestrel refuses to echo a non-ASCII or control character in a response header, which
    // failed the request after the handler ran, so such a value is replaced by the generated id.
    [Theory]
    [InlineData(0xE9)] // Latin small e with acute, built from its code point so this file stays ASCII.
    [InlineData(0x01)]
    public async Task InvokeAsync_WithANonPrintableAsciiHeader_FallsBackToAGeneratedId(int codePoint)
    {
        var header = "caf" + (char)codePoint + "-123";
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);

        var sut = new CorrelationIdMiddleware(_ => Task.CompletedTask);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[CorrelationIdMiddleware.HeaderName] = header;

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        capturedId.Should().NotBe(header);
        capturedId.Should().NotBeNullOrWhiteSpace();
    }

    // A line break as the LAST character is the case a `$`-anchored pattern would let through
    // (`$` also matches before a trailing line feed), so it is pinned separately.
    [Theory]
    [InlineData(0x0A)]
    [InlineData(0x0D)]
    public async Task InvokeAsync_WithATrailingLineBreak_FallsBackToAGeneratedId(int codePoint)
    {
        var header = "abc-123" + (char)codePoint;
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);

        var sut = new CorrelationIdMiddleware(_ => Task.CompletedTask);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[CorrelationIdMiddleware.HeaderName] = header;

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        capturedId.Should().NotBeNullOrWhiteSpace();
        capturedId.Should().NotContainAny("\r", "\n");
    }

    // ── Registers OnStarting callback for response header ──
    [Fact]
    public async Task InvokeAsync_RegistersOnStartingCallback_ThatSetsResponseHeader()
    {
        const string expectedId = "echo-test-id";
        var correlationContext = new Mock<ICorrelationContext>();

        // Track registered OnStarting callbacks
        Func<object, Task>? registeredCallback = null;
        object? registeredState = null;

        var responseFeature = new Mock<IHttpResponseFeature>();
        responseFeature.SetupGet(x => x.Headers).Returns(new HeaderDictionary());
        responseFeature.Setup(x => x.OnStarting(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
            .Callback<Func<object, Task>, object>((cb, state) =>
            {
                registeredCallback = cb;
                registeredState = state;
            });

        var requestFeature = new Mock<IHttpRequestFeature>();
        var requestHeaders = new HeaderDictionary
        {
            [CorrelationIdMiddleware.HeaderName] = expectedId,
        };
        requestFeature.SetupGet(x => x.Headers).Returns(requestHeaders);

        var features = new FeatureCollection();
        features.Set(requestFeature.Object);
        features.Set(responseFeature.Object);

        var httpContext = new DefaultHttpContext(features);

        var sut = new CorrelationIdMiddleware(_ => Task.CompletedTask);

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        // Verify OnStarting was called
        registeredCallback.Should().NotBeNull();

        // Execute the callback and verify it sets the header
        await registeredCallback!(registeredState!);

        httpContext.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString()
            .Should().Be(expectedId);
    }

    // M121: caller-supplied values are normalized.
    [Fact]
    public async Task InvokeAsync_WithAnOverlongHeader_KeepsTheFirst64CharactersAndEchoesThem()
    {
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);

        Func<object, Task>? registeredCallback = null;
        object? registeredState = null;
        var responseFeature = new Mock<IHttpResponseFeature>();
        responseFeature.SetupGet(x => x.Headers).Returns(new HeaderDictionary());
        responseFeature.Setup(x => x.OnStarting(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
            .Callback<Func<object, Task>, object>((cb, state) =>
            {
                registeredCallback = cb;
                registeredState = state;
            });
        var requestFeature = new Mock<IHttpRequestFeature>();
        requestFeature.SetupGet(x => x.Headers).Returns(new HeaderDictionary
        {
            [CorrelationIdMiddleware.HeaderName] = new string('a', 100),
        });
        var features = new FeatureCollection();
        features.Set(requestFeature.Object);
        features.Set(responseFeature.Object);
        var httpContext = new DefaultHttpContext(features);

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(httpContext, correlationContext.Object);
        await registeredCallback!(registeredState!);

        capturedId.Should().Be(new string('a', 64), "the persisted correlation columns are 64 characters wide");
        httpContext.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString().Should().Be(capturedId);
    }

    [Fact]
    public async Task InvokeAsync_WithABlankHeader_GeneratesAnId()
    {
        string? capturedId = null;
        var correlationContext = new Mock<ICorrelationContext>();
        correlationContext.Setup(x => x.SetCorrelationId(It.IsAny<string>()))
            .Callback<string>(id => capturedId = id);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[CorrelationIdMiddleware.HeaderName] = "   ";

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(httpContext, correlationContext.Object);

        capturedId.Should().NotBeNullOrWhiteSpace("a blank header is treated as absent, not stored");
    }

    // ── Calls next middleware ──
    [Fact]
    public async Task InvokeAsync_CallsNextMiddleware()
    {
        var nextCalled = false;
        var correlationContext = new Mock<ICorrelationContext>();

        var sut = new CorrelationIdMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var httpContext = new DefaultHttpContext();

        await sut.InvokeAsync(httpContext, correlationContext.Object);

        nextCalled.Should().BeTrue();
    }
}
