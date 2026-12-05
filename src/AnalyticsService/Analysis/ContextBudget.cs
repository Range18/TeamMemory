using System.Text;
using System.Text.Json;
using AnalyticsService.Contracts.Llm;

namespace AnalyticsService.Analysis;

public static class ContextBudget
{
    // UTF-8 bytes conservatively bound input size, including JSON escaping and system instructions.
    // Output tokens reserve four bytes each; the configured budget is an application limit, not a model tokenizer.
    public static AnalysisInput Fit(AnalysisInput input, int budget, int outputTokens)
    {
        var notices = input.Truncations.ToList();
        while (Size(input, outputTokens) > budget)
        {
            var removablePerson = input.Participants.LastOrDefault(p => !input.Messages.Any(m => m.EmployeeId == p.EmployeeId
                || p.Names.Any(n => m.Text.Contains(n, StringComparison.OrdinalIgnoreCase)))
                && !input.Tasks.Any(t => t.EmployeeId == p.EmployeeId));
            if (removablePerson is not null)
            {
                input = input with { Participants = input.Participants.Where(p => p != removablePerson).ToArray() };
                if (!notices.Contains("unreferenced_participants_removed")) notices.Add("unreferenced_participants_removed");
            }
            else if (input.ContextMessages.Any(c => !c.Reasons.Contains("reply")))
            {
                var drop = input.ContextMessages.Last(c => !c.Reasons.Contains("reply"));
                input = input with { ContextMessages = input.ContextMessages.Where(c => c != drop).ToArray() };
                if (!notices.Contains("recent_messages_removed")) notices.Add("recent_messages_removed");
            }
            else if (input.ExternalObjects.Any(o => o.Details is not null))
            {
                var drop = input.ExternalObjects.Last(o => o.Details is not null);
                input = input with { ExternalObjects = input.ExternalObjects.Select(o => o == drop ? o with { Details = null } : o).ToArray() };
                if (!notices.Contains("external_details_removed")) notices.Add("external_details_removed");
            }
            else if (input.TaskHistory.Length > 0)
            {
                input = input with { TaskHistory = input.TaskHistory[..^1] };
                if (!notices.Contains("task_history_removed")) notices.Add("task_history_removed");
            }
            else throw new AnalysisValidationException("request_budget_exceeded_by_required_context");
            input = input with { Truncations = notices.ToArray() };
        }
        return input;
    }

    public static long Size(AnalysisInput input, int outputTokens) =>
        JsonSerializer.SerializeToUtf8Bytes(new ChatCompletionRequest(new string('m', 256),
            [new("system", AnalysisPrompt.SystemInstructions), new("user", AnalysisJson.Write(input))],
            outputTokens, new("json_object"))).LongLength + outputTokens * 4L;
}
