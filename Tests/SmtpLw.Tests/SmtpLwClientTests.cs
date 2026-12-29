// ***********************************************************************
// Assembly         : SmtpLw.Tests
// Author           : Guilherme Branco Stracini
// Created          : 19/01/2023
//
// Last Modified By : Guilherme Branco Stracini
// Last Modified On : 19/01/2023
// ***********************************************************************
// <copyright file="SmtpLwClientTests.cs" company="SmtpLw.Tests">
//     Copyright (c) Guilherme Branco Stracini ME. All rights reserved.
// </copyright>
// <summary></summary>
// ***********************************************************************
namespace SmtpLw.Tests
{
    using System;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using NSubstitute;
    using SmtpLw.Models;
    using Xunit;

    public class SmtpLwClientTests : IDisposable
    {
        private readonly StubHandler _handler = new StubHandler();
        private readonly HttpClient _httpClient;
        private readonly SmtpLwClient _client;

        public SmtpLwClientTests()
        {
            _httpClient = new HttpClient(_handler)
            {
                BaseAddress = new Uri("https://example.invalid/v1/"),
            };
            _client = new SmtpLwClient(_httpClient);
        }

        public void Dispose() => _httpClient.Dispose();

        [Fact]
        public void ConstructorRejectsNullHttpClient()
        {
            Assert.Throws<ArgumentNullException>("httpClient", () =>
                new SmtpLwClient((HttpClient)null)
            );
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task SendMessageReportsAllMissingFieldsBeforeSending(string value)
        {
            var message = new MessageModel
            {
                Subject = value,
                Body = value,
                From = value,
                To = value,
            };

            var error = await Assert.ThrowsAsync<SmtpLwException>(() =>
                _client.SendMessageAsync(message, CancellationToken.None)
            );

            Assert.Contains("Message subject cannot be empty or null", error.Message);
            Assert.Contains("Message body cannot be empty or null", error.Message);
            Assert.Contains("Message from cannot be empty or null", error.Message);
            Assert.Contains("Message to cannot be empty or null", error.Message);
            Assert.Empty(_handler.Respond.ReceivedCalls());
        }

        [Fact]
        public async Task SendMessageAcceptsValuesAtTheLimits()
        {
            using var response = new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    """{"data":{"id":73}}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            _handler.Respond(Arg.Any<CancellationToken>()).Returns(response);

            var id = await _client.SendMessageAsync(MessageAtLimits(), CancellationToken.None);

            Assert.Equal(73, id);
            Assert.Single(_handler.Respond.ReceivedCalls());
        }

        [Fact]
        public async Task SendMessageReportsAllExceededLimitsBeforeSending()
        {
            var message = MessageAtLimits();
            message.Subject += "x";
            message.Body += "x";
            message.Headers.Add("X-Extra", "value");

            var error = await Assert.ThrowsAsync<SmtpLwException>(() =>
                _client.SendMessageAsync(message, CancellationToken.None)
            );

            Assert.Contains("subject cannot be higher than 998", error.Message);
            Assert.Contains("body cannot be higher than 1048576", error.Message);
            Assert.Contains("Cannot send more than 50 headers", error.Message);
            Assert.Empty(_handler.Respond.ReceivedCalls());
        }

        [Fact]
        public async Task GetMessageStatusPropagatesTransportFailure()
        {
            var failure = new HttpRequestException("Connection refused");
            _handler
                .Respond(Arg.Any<CancellationToken>())
                .Returns(Task.FromException<HttpResponseMessage>(failure));

            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                _client.GetMessageStatusAsync(42, CancellationToken.None)
            );

            Assert.Same(failure, error);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CallerCanCancelAnInFlightRequest(bool sendMessage)
        {
            var response = new TaskCompletionSource<HttpResponseMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            _handler
                .Respond(Arg.Any<CancellationToken>())
                .Returns(call => response.Task.WaitAsync(call.Arg<CancellationToken>()));
            using var cancellation = new CancellationTokenSource();

            Task request = sendMessage
                ? _client.SendMessageAsync(
                    new MessageModel
                    {
                        Subject = "Subject",
                        Body = "Body",
                        From = "from@example.com",
                        To = "to@example.com",
                    },
                    cancellation.Token
                )
                : _client.GetMessageStatusAsync(42, cancellation.Token);

            Assert.Single(_handler.Respond.ReceivedCalls());
            cancellation.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                request.WaitAsync(TimeSpan.FromSeconds(5))
            );
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }

        private static MessageModel MessageAtLimits() =>
            new MessageModel
            {
                Subject = new string('s', 998),
                Body = new string('b', 1048576),
                From = "from@example.com",
                To = "to@example.com",
                Headers = Enumerable.Range(1, 50).ToDictionary(i => $"X-Header-{i}", i => "value"),
            };

        private sealed class StubHandler : HttpMessageHandler
        {
            public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; } =
                Substitute.For<Func<CancellationToken, Task<HttpResponseMessage>>>();

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken
            ) => Respond(cancellationToken);
        }
    }
}
