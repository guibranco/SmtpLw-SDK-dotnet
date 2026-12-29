namespace SmtpLw.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Net.Mail;
    using System.Threading;
    using System.Threading.Tasks;
    using SmtpLw.Models;
    using WireMock.RequestBuilders;
    using WireMock.ResponseBuilders;
    using WireMock.Server;
    using Xunit;

    public class SmtpLwClientIntegrationTests : IDisposable
    {
        private readonly WireMockServer _server = WireMockServer.Start();
        private readonly HttpClient _httpClient;
        private readonly SmtpLwClient _client;

        public SmtpLwClientIntegrationTests()
        {
            _httpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"{_server.Url}/v1/"),
            };
            _httpClient.DefaultRequestHeaders.Add("x-auth-token", "test-token");
            _client = new SmtpLwClient(_httpClient);
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            _server.Dispose();
        }

        [Fact]
        public async Task SendMessagePostsJsonAndReturnsTheCreatedId()
        {
            var message = CreateMessage();
            message.CarbonCopy = new[] { "cc@example.com" };
            message.BlindCarbonCopy = new[] { "bcc@example.com" };
            message.Headers = new Dictionary<string, string> { { "Content-Type", "text/plain" } };

            _server
                .Given(
                    PostMessages()
                        .WithBodyAsJson(
                            new
                            {
                                subject = message.Subject,
                                body = message.Body,
                                from = message.From,
                                to = message.To,
                                cc = message.CarbonCopy,
                                bcc = message.BlindCarbonCopy,
                                headers = message.Headers,
                            }
                        )
                )
                .RespondWith(
                    Response
                        .Create()
                        .WithStatusCode(HttpStatusCode.Created)
                        .WithHeader("Content-Type", "application/json")
                        .WithHeader("Location", $"{_server.Url}/v1/messages/4729")
                        .WithBodyAsJson(new { data = new { id = 4729 } })
                );

            var id = await _client.SendMessageAsync(message, CancellationToken.None);

            Assert.Equal(4729, id);
            Assert.Single(_server.LogEntries);
        }

        [Theory]
        [InlineData(
            """{"errors":[{"detail":"Missing sender"},{"detail":"Missing recipient"}]}""",
            "Missing sender,Missing recipient"
        )]
        [InlineData("{}", "")]
        public async Task SendMessageReportsBadRequestWithOrWithoutDetails(
            string body,
            string details
        )
        {
            _server
                .Given(PostMessages())
                .RespondWith(
                    Response
                        .Create()
                        .WithStatusCode(HttpStatusCode.BadRequest)
                        .WithHeader("Content-Type", "application/json")
                        .WithBody(body)
                );

            var error = await Assert.ThrowsAsync<SmtpLwException>(() =>
                _client.SendMessageAsync(CreateMessage(), CancellationToken.None)
            );

            Assert.Equal(
                $"Unable to send message, for the following reason(s): {details}",
                error.Message
            );
        }

        [Fact]
        public async Task SendMessageRejectsAnInvalidToken()
        {
            _server
                .Given(PostMessages())
                .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Unauthorized));

            var error = await Assert.ThrowsAsync<SmtpException>(() =>
                _client.SendMessageAsync(CreateMessage(), CancellationToken.None)
            );

            Assert.Equal("Invalid authorization token", error.Message);
        }

        [Theory]
        [InlineData(403, "Unverified sender")]
        [InlineData(413, "Too many recipients")]
        [InlineData(415, "Unsupported media type")]
        [InlineData(500, "Queue unavailable")]
        public async Task SendMessageIncludesFailureStatusAndBody(int statusCode, string body)
        {
            _server
                .Given(PostMessages())
                .RespondWith(Response.Create().WithStatusCode(statusCode).WithBody(body));

            var error = await Assert.ThrowsAsync<SmtpLwException>(() =>
                _client.SendMessageAsync(CreateMessage(), CancellationToken.None)
            );

            Assert.Equal($"Response {statusCode} with content {body}", error.Message);
        }

        [Fact]
        public async Task GetMessageStatusReturnsDeliveryDetails()
        {
            _server
                .Given(
                    Request
                        .Create()
                        .UsingGet()
                        .WithPath("/v1/messages/4729")
                        .WithHeader("x-auth-token", "test-token")
                )
                .RespondWith(
                    Response
                        .Create()
                        .WithStatusCode(HttpStatusCode.OK)
                        .WithHeader("Content-Type", "application/json")
                        .WithBodyAsJson(
                            new
                            {
                                id = 4729,
                                status = "delivered",
                                response = "250 OK",
                                to = "recipient@example.com",
                            }
                        )
                );

            var status = await _client.GetMessageStatusAsync(4729, CancellationToken.None);

            Assert.Equal(4729, status.Id);
            Assert.Equal("delivered", status.Status);
            Assert.Equal("250 OK", status.Response);
            Assert.Equal("recipient@example.com", status.To);
            Assert.Single(_server.LogEntries);
        }

        [Theory]
        [InlineData(401, "Unauthorized")]
        [InlineData(404, "Message not found")]
        [InlineData(500, "Status unavailable")]
        public async Task GetMessageStatusIncludesFailureStatusAndBody(int statusCode, string body)
        {
            _server
                .Given(Request.Create().UsingGet().WithPath("/v1/messages/99"))
                .RespondWith(Response.Create().WithStatusCode(statusCode).WithBody(body));

            var error = await Assert.ThrowsAsync<SmtpLwException>(() =>
                _client.GetMessageStatusAsync(99, CancellationToken.None)
            );

            Assert.Equal($"Response {statusCode} with content {body}", error.Message);
        }

        [Fact]
        public async Task GetMessageStatusTimesOutWaitingForASlowResponse()
        {
            _server
                .Given(Request.Create().UsingGet().WithPath("/v1/messages/42"))
                .RespondWith(
                    Response
                        .Create()
                        .WithStatusCode(HttpStatusCode.OK)
                        .WithDelay(TimeSpan.FromSeconds(3))
                );
            _httpClient.Timeout = TimeSpan.FromMilliseconds(500);

            var error = await Assert.ThrowsAsync<TaskCanceledException>(() =>
                _client.GetMessageStatusAsync(42, CancellationToken.None)
            );

            Assert.IsType<TimeoutException>(error.InnerException);
        }

        private static IRequestBuilder PostMessages() =>
            Request
                .Create()
                .UsingPost()
                .WithPath("/v1/messages")
                .WithHeader("x-auth-token", "test-token")
                .WithHeader("Content-Type", "application/json*");

        private static MessageModel CreateMessage() =>
            new MessageModel
            {
                Subject = "Test message",
                Body = "Olá, mundo!",
                From = "sender@example.com",
                To = "recipient@example.com",
            };
    }
}
