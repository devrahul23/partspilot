namespace Relister.Domain.Services;

public sealed record ParsedCsvRow(string Sku, int Quantity);

public sealed record CsvValidationResult(
    bool IsValid,
    IReadOnlyList<ParsedCsvRow> Rows,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Hardened CSV validator implementing v0.4 Section 9:
/// enforces size/row limits, strict SKU/quantity validation, duplicate detection,
/// and blocks spreadsheet formula injection payloads.
/// </summary>
public static class CsvSafetyValidator
{
    public const int MaxFileBytes = 5 * 1024 * 1024; // 5 MB
    public const int MaxRows = 25_000;

    private static readonly char[] FormulaPrefixes = ['=', '+', '-', '@', '\t', '\r'];

    public static CsvValidationResult ValidateAndParse(string csvContent, long byteLength)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var rows = new List<ParsedCsvRow>();

        if (byteLength <= 0 || string.IsNullOrWhiteSpace(csvContent))
        {
            errors.Add("CSV file is empty.");
            return new CsvValidationResult(false, rows, errors, warnings);
        }

        if (byteLength > MaxFileBytes)
        {
            errors.Add($"CSV exceeds maximum allowed size of {MaxFileBytes / (1024 * 1024)} MB.");
            return new CsvValidationResult(false, rows, errors, warnings);
        }

        var lines = csvContent.Replace("\r\n", "\n", StringComparison.Ordinal)
                              .Replace("\r", "\n", StringComparison.Ordinal)
                              .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        if (lines.Length < 2)
        {
            errors.Add("CSV must contain a header row and at least one data row.");
            return new CsvValidationResult(false, rows, errors, warnings);
        }

        var headers = SplitCsvLine(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToArray();
        var skuIdx = Array.FindIndex(headers, h => h is "sku" or "inventory_sku");
        var qtyIdx = Array.FindIndex(headers, h => h is "quantity" or "qty" or "available_quantity");

        if (skuIdx < 0 || qtyIdx < 0)
        {
            errors.Add("CSV header must include 'sku' and 'quantity' columns.");
            return new CsvValidationResult(false, rows, errors, warnings);
        }

        if (lines.Length - 1 > MaxRows)
        {
            errors.Add($"CSV exceeds maximum allowed {MaxRows} data rows.");
            return new CsvValidationResult(false, rows, errors, warnings);
        }

        var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var cols = SplitCsvLine(lines[i]);
            if (cols.Length <= Math.Max(skuIdx, qtyIdx))
            {
                errors.Add($"Line {lineNumber}: insufficient columns.");
                continue;
            }

            var rawSku = cols[skuIdx].Trim();
            var rawQty = cols[qtyIdx].Trim();

            if (string.IsNullOrWhiteSpace(rawSku))
            {
                errors.Add($"Line {lineNumber}: SKU is empty.");
                continue;
            }

            if (IsPotentialFormula(rawSku) || IsPotentialFormula(rawQty))
            {
                errors.Add($"Line {lineNumber}: rejected potential spreadsheet formula prefix.");
                continue;
            }

            if (!int.TryParse(rawQty, out var qty) || qty < 0)
            {
                errors.Add($"Line {lineNumber}: quantity '{rawQty}' must be a non-negative integer.");
                continue;
            }

            if (!seenSkus.Add(rawSku))
            {
                warnings.Add($"Line {lineNumber}: duplicate SKU '{rawSku}' detected; downstream eligibility will block ambiguous SKUs.");
            }

            rows.Add(new ParsedCsvRow(rawSku, qty));
        }

        return new CsvValidationResult(errors.Count == 0, rows, errors, warnings);
    }

    public static bool IsPotentialFormula(string value) =>
        !string.IsNullOrEmpty(value) && FormulaPrefixes.Contains(value[0]);

    private static string[] SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result.ToArray();
    }
}
