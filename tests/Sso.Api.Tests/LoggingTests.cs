using System.Text;

using Bump.Sdk;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sso.Api.Tests
{
    /// <summary>
    /// Error logs reach Bump. A bare <c>UseSerilog()</c> installs a logger factory that
    /// never calls the providers registered on <c>builder.Logging</c>, so the Bump
    /// provider can be registered, configured and enabled while receiving nothing. No
    /// startup check notices that, and no error report ever says so.
    /// </summary>
    public class LoggingTests : IDisposable
    {
        private readonly TestIdentityProvider _idp;
        private readonly CapturingProvider _capture = new();
        private readonly WebApplicationFactory<Program> _factory;

        public LoggingTests()
        {
            _idp = new TestIdentityProvider(BrokerFactory.Company);
            _factory = new BrokerFactory(_idp).WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                    services.AddSingleton<ILoggerProvider>(_capture)));
        }

        public void Dispose()
        {
            _factory.Dispose();
            _idp.Dispose();
        }

        [Fact]
        public void The_bump_provider_is_registered()
        {
            var providers = _factory.Services.GetServices<ILoggerProvider>();

            Assert.Contains(providers, p => p is BumpLoggerProvider);
        }

        [Fact]
        public void An_error_log_reaches_registered_providers()
        {
            var logger = _factory.Services.GetRequiredService<ILogger<LoggingTests>>();

            logger.LogError(new InvalidOperationException("probe"), "Broker failed.");

            var entry = Assert.Single(_capture.Errors);
            Assert.Equal("probe", entry.Message);
        }

        // What a scanner or a curious visitor can send without signing in to anything.
        // Each is refused, and none may become a Bump report: an error log here is an
        // email, and a stranger should not be able to send one.
        [Theory]
        [InlineData("GET", "logout-complete", null, null)]
        [InlineData("GET", "logout-complete?SAMLResponse=garbage", null, null)]
        [InlineData("POST", "acs", null, null)]
        [InlineData("POST", "acs", "application/json", "{}")]
        [InlineData("POST", "acs", "application/x-www-form-urlencoded", "RelayState=x")]
        [InlineData("POST", "acs", "application/x-www-form-urlencoded", "SAMLResponse=garbage")]
        [InlineData("POST", "acs", "application/x-www-form-urlencoded", "SAMLResponse=PHNhbWw%2BPC9zYW1sPg%3D%3D")]
        public async Task Junk_from_a_stranger_is_not_reported(
            string method, string path, string? contentType, string? body)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
            });

            using var request = new HttpRequestMessage(
                new HttpMethod(method), $"/saml/{BrokerFactory.Company}/{path}");
            if (contentType is not null)
                request.Content = new StringContent(body ?? "", Encoding.UTF8, contentType);

            var response = await client.SendAsync(request);

            Assert.True((int)response.StatusCode < 500, $"Answered {(int)response.StatusCode}.");
            Assert.Empty(_capture.Errors);
        }

        private sealed class CapturingProvider : ILoggerProvider
        {
            public List<Exception> Errors { get; } = [];

            public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

            public void Dispose() { }

            private sealed class CapturingLogger(CapturingProvider provider) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

                public void Log<TState>(
                    LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                    Func<TState, Exception?, string> formatter)
                {
                    if (IsEnabled(logLevel) && exception is not null)
                        lock (provider.Errors)
                            provider.Errors.Add(exception);
                }
            }
        }
    }
}
