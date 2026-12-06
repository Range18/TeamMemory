using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AnalyticsService.Contracts.Llm;
using Microsoft.Extensions.Options;
using Shared.Observability;

namespace AnalyticsService.Analysis;

public sealed class HttpMessageBatchAnalyzer(IHttpClientFactory clientFactory, IOptions<LlmApiOptions> options)
    : IMessageBatchAnalyzer
{
    public const string HttpClientName = "LlmApi";

    public async Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var payload = AnalysisJson.Write(input);
        using var activity = TeamMemoryTelemetry.ActivitySource.StartActivity("llm.analyze", ActivityKind.Internal);
        activity?.SetTag("llm.model", settings.Model);
        activity?.SetTag("llm.batch_id", input.BatchId);
        activity?.SetTag("llm.messages", input.Messages.Length);
        activity?.SetTag("llm.input_chars", payload.Length);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint)
            {
                Content = JsonContent.Create(new ChatCompletionRequest(
                    settings.Model,
                    [new("system", AnalysisPrompt.SystemInstructions), new("user", payload)],
                    settings.MaxTokens,
                    settings.UseJsonMode ? new ChatResponseFormat("json_object") : null))
            };
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);

            using var client = clientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
                throw new LlmDeliveryException(response.StatusCode, retryAfter);
            }

            var completion = await response.Content.ReadFromJsonAsync<ChatCompletionResponse>(cancellationToken: timeout.Token);
            var choice = completion?.Choices?.FirstOrDefault()
                ?? throw new AnalysisValidationException("LLM API returned no completion choices.");
            if (choice.FinishReason is not (null or "stop"))
                throw new AnalysisValidationException("LLM API did not return a complete analysis response.");
            var content = choice.Message?.Content;
            if (string.IsNullOrWhiteSpace(content))
                throw new AnalysisValidationException("LLM API returned empty analysis content.");

            activity?.SetTag("llm.finish_reason", choice.FinishReason);
            activity?.SetTag("llm.content_chars", content.Length);
            return AnalysisJson.Read<AnalysisResult>(content.Trim());
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
    }
}
