using System.Text;

namespace Movewise.Core.Preflight;

/// <summary>The pre-flight report as CSV: every finding and every policy's outcome, for change records.</summary>
public static class ReportCsv
{
    public static string Write(PreflightReport report, string source, string destination)
    {
        var text = new StringBuilder();
        text.AppendLine($"Movewise pre-flight,{Csv.Field(source)} to {Csv.Field(destination)},{DateTime.Now:yyyy-MM-dd HH:mm}");
        text.AppendLine();
        text.AppendLine("Severity,Finding,Detail,Item");
        foreach (var finding in report.Findings)
        {
            IReadOnlyList<string> items = finding.Items.Count == 0 ? [""] : finding.Items;
            foreach (var item in items)
                text.AppendLine(string.Join(",", finding.Severity.ToString(), Csv.Field(finding.Title), Csv.Field(finding.Detail), Csv.Field(item)));
        }

        text.AppendLine();
        text.AppendLine("Policy,Type,Outcome,Reasons,Changes");
        foreach (var policy in report.Policies)
        {
            text.AppendLine(string.Join(",",
                Csv.Field(policy.Source.DisplayName),
                Csv.Field(policy.Source.Type.DisplayName),
                policy.Outcome.ToString(),
                Csv.Field(string.Join(" | ", policy.Reasons)),
                Csv.Field(string.Join(" | ", policy.Policy.Changes.Select(c => c.Description)))));
        }
        return text.ToString();
    }
}
