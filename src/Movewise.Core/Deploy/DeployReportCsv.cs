using System.Text;

namespace Movewise.Core.Deploy;

/// <summary>What a run created, failed or skipped, with the new IDs, as CSV for change records.</summary>
public static class DeployReportCsv
{
    public static string Write(DeployRun run)
    {
        var text = new StringBuilder();
        text.AppendLine($"Movewise deployment {run.RunId},{Csv.Field(run.SourceName)} to {Csv.Field(run.DestinationName)},{run.Started:yyyy-MM-dd HH:mm}");
        text.AppendLine();
        text.AppendLine("Name,Type,Status,DestinationId,SourceId,Message,FollowUp");
        foreach (var step in run.Steps)
        {
            text.AppendLine(string.Join(",",
                Csv.Field(step.DisplayName),
                Csv.Field(step.TypeName),
                step.Status.ToString(),
                Csv.Field(step.DestinationId ?? ""),
                Csv.Field(step.SourceId),
                Csv.Field(step.Message ?? ""),
                Csv.Field(string.Join(" | ", step.Notes))));
        }
        return text.ToString();
    }
}
