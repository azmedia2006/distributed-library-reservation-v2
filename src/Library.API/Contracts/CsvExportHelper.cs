using System.Text;

namespace Library.API.Contracts;

public static class CsvExportHelper
{
    public static string EscapeField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sanitized = NeutralizeFormula(value);
        var needsQuoting = sanitized.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuoting)
        {
            return sanitized;
        }

        return $"\"{sanitized.Replace("\"", "\"\"")}\"";
    }

    public static string BuildRow(params string?[] fields) =>
        string.Join(",", fields.Select(EscapeField));

    public static byte[] ToUtf8BomBytes(string csvContent)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(csvContent);
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    // Prefix formula-trigger characters with a single quote so spreadsheet apps do not execute cell formulas.
    private static string NeutralizeFormula(string value)
    {
        var trimmedStart = value.TrimStart();
        if (trimmedStart.Length > 0 && IsFormulaTrigger(trimmedStart[0]))
        {
            return $"'{value}";
        }

        if (value[0] is '\t' or '\r')
        {
            return $"'{value}";
        }

        return value;
    }

    private static bool IsFormulaTrigger(char ch) =>
        ch is '=' or '+' or '-' or '@';
}
