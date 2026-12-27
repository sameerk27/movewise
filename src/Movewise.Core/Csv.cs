namespace Movewise.Core;

/// <summary>Values for the CSV files Movewise saves, which are mostly opened in Excel.</summary>
static class Csv
{
    /// <summary>A value as a CSV field: neutralized, and quoted where it needs to be.</summary>
    public static string Field(string value)
    {
        value = Neutralize(value);
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    /// <summary>
    /// Stops Excel running a value as a formula: a policy name may start with "=". A leading tab or carriage return
    /// can hide one from that check in some importers, so those are neutralized too.
    /// </summary>
    public static string Neutralize(string value) => StartsFormula(value) ? "'" + value : value;

    /// <summary>The value as it was before <see cref="Neutralize"/>, for files that are read back.</summary>
    public static string Plain(string value) => value.StartsWith('\'') && StartsFormula(value[1..]) ? value[1..] : value;

    static bool StartsFormula(string value) => value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r';
}
