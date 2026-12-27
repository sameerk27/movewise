using System.Text;

namespace Movewise.Core.Export;

/// <summary>The settings to recreate by hand, as a CSV file to open in Excel.</summary>
public static class ManualSetupCsv
{
    public static string Write(IReadOnlyList<ManualSetupItem> items, IReadOnlyList<string> warnings)
    {
        var text = new StringBuilder();
        text.AppendLine("Area,Name,Details");
        foreach (var item in items)
            Row(text, item.Area, item.Name, item.Details);
        foreach (var warning in warnings)
            Row(text, "Read warning", "", warning);
        return text.ToString();
    }

    static void Row(StringBuilder text, params string[] values) => text.AppendLine(string.Join(",", values.Select(Csv.Field)));
}
