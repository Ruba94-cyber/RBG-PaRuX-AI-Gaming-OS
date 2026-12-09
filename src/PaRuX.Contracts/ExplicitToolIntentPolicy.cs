using System;
using System.Linq;

namespace PaRuX.Contracts;

/// <summary>Shared Windows UI and Core gate for explicit requests to select a tool model.</summary>
public static class ExplicitToolIntentPolicy
{
    private static readonly string[] ToolRequestLeads =
    {
        "call the tool", "use the tool", "use the tools", "chiama lo strumento",
        "usa lo strumento", "usa gli strumenti", "chiama la funzione", "usa il tool", "usa i tool"
    };

    private static readonly string[] ToolInfinitiveLeads =
    {
        "usare il tool", "usare lo strumento", "usare gli strumenti", "chiamare lo strumento", "chiamare la funzione"
    };

    private static readonly string[] ToolPoliteLeads =
    {
        "please ", "please, ", "can you ", "could you ", "per favore ", "per favore, ", "puoi ", "puoi, ", "potresti ", "potresti, "
    };

    public static bool MatchesNormalized(string text)
    {
        // Merely discussing tool calling or quoting a command must not pin a
        // different model or turn an ordinary question into a routing refusal.
        string start = text.Trim();
        if (start is "tool_use" or "tool.use") return true;
        bool hasRequestPrefix = false;
        for (int i = 0; i < 2; i++)
        {
            string? prefix = ToolPoliteLeads.FirstOrDefault(value => start.StartsWith(value, StringComparison.Ordinal));
            if (prefix is null) break;
            hasRequestPrefix = true;
            start = start[prefix.Length..].TrimStart();
        }
        return StartsWithToolLead(start, ToolRequestLeads)
            || (hasRequestPrefix && StartsWithToolLead(start, ToolInfinitiveLeads));
    }

    private static bool StartsWithToolLead(string start, string[] leads)
    {
        foreach (string lead in leads)
        {
            if (start.StartsWith(lead, StringComparison.Ordinal)
                && (start.Length == lead.Length || (char.IsWhiteSpace(start[lead.Length])
                    || start[lead.Length] is ',' or ':' or '.' or '?' or '!')))
                return true;
        }
        return false;
    }
}
