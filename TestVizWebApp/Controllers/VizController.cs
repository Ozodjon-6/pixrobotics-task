using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace TestVizWebApp.Controllers;

/// <summary>
/// Контроллер для загрузки CSV и генерации столбчатых данных для визуализации.
/// </summary>
[ApiController]
[Route("api/V0")]
public class VizController : ControllerBase
{
    /// <summary>
    /// Загрузить новый CSV-набор для анализа.В
    /// </summary>
    /// <param name="file">CSV-файл</param>
    /// <returns>Результат загрузки, включая списки полей для категорий и мер.</returns>
    [HttpPost("dataset")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UploadCsvAsync([Required] IFormFile file)
    {
        if (file is null || file.Length == 0)
            return BadRequest("CSV file is required.");

        var ext = Path.GetExtension(file.FileName);
        if (!string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Only .csv files are supported.");

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        ms.Position = 0;

        var hash = DatasetStore.ComputeSha256Hex(ms);
        if (DatasetStore.TryFindByHash(hash, out var existingId))
            return Conflict($"Dataset already uploaded (datasetId={existingId}).");

        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        var parsed = CsvMiniParser.Read(reader);

        if (parsed.Headers.Count == 0)
            return BadRequest("CSV must contain a header line.");

        if (parsed.Headers.Any(h => string.IsNullOrWhiteSpace(h)))
            return BadRequest("Header contains empty column name.");

        // Заголовки должны быть уникальны
        var headerSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in parsed.Headers)
        {
            if (!headerSet.Add(h))
                return BadRequest($"Duplicate header column: '{h}'.");
        }

        // ETL: удаляем строки, где есть пустая ячейка
        var headerCount = parsed.Headers.Count;
        var rows = new List<string[]>(capacity: parsed.Rows.Count);

        foreach (var row in parsed.Rows)
        {
            if (row.Length != headerCount)
                continue; // строка "кривая" -> фактически пустоты/несоответствие

            var hasEmpty = false;
            for (int i = 0; i < headerCount; i++)
            {
                if (string.IsNullOrWhiteSpace(row[i]))
                {
                    hasEmpty = true;
                    break;
                }
            }
            if (hasEmpty) continue;

            rows.Add(row);
        }

        // Определяем numeric (меры) и не numeric (категории)
        var isNumeric = new bool[headerCount];
        if (rows.Count > 0)
        {
            for (int c = 0; c < headerCount; c++)
            {
                bool ok = true;
                foreach (var r in rows)
                {
                    if (!TryParseDouble(r[c], out _))
                    {
                        ok = false;
                        break;
                    }
                }
                isNumeric[c] = ok;
            }
        }

        var categoryFields = new List<string>();
        var measureFields = new List<string>();
        for (int i = 0; i < headerCount; i++)
        {
            if (isNumeric[i]) measureFields.Add(parsed.Headers[i]);
            else categoryFields.Add(parsed.Headers[i]);
        }

        var dataset = new Dataset(parsed.Headers.ToArray(), rows, hash);
        var id = DatasetStore.Add(dataset);

        return Ok(new DatasetUploadResponse
        {
            DatasetId = id,
            Count = rows.Count,
            CategoryFields = categoryFields,
            MeasureFields = measureFields
        });
    }

    /// <summary>
    /// Получить агрегированные данные для столбчатой диаграммы.
    /// </summary>
    [HttpPost("viz/bar")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<BarChartResponse> GetBarData([FromQuery(Name = "dataset_id")] int datasetId, [FromBody] BarChartRequest request)
    {
        if (!DatasetStore.TryGet(datasetId, out var ds))
            return NotFound("Dataset not found. Upload a CSV first.");

        // 404 если файл только с заголовками / нет данных
        if (ds.Rows.Count == 0)
            return NotFound("Dataset has no data rows (only headers or all rows were filtered out).");

        if (request is null)
            return BadRequest("Request body is required.");

        if (string.IsNullOrWhiteSpace(request.CategoryField))
            return BadRequest("category_field is required.");

        if (request.Measure is null)
            return BadRequest("measure is required.");

        if (string.IsNullOrWhiteSpace(request.Measure.Field))
            return BadRequest("measure.field is required.");

        if (string.IsNullOrWhiteSpace(request.Measure.Aggregation))
            return BadRequest("measure.aggregation is required.");

        var agg = request.Measure.Aggregation.Trim().ToUpperInvariant();
        if (agg is not ("SUM" or "AVG" or "COUNT"))
            return BadRequest("measure.aggregation must be one of: SUM, AVG, COUNT.");

        if (!ds.TryGetColumnIndex(request.CategoryField, out var catIdx))
            return BadRequest($"Unknown category_field: '{request.CategoryField}'.");

        if (!ds.TryGetColumnIndex(request.Measure.Field, out var measIdx))
            return BadRequest($"Unknown measure.field: '{request.Measure.Field}'.");

        // Category filter
        HashSet<string>? filterSet = null;
        if (request.CategoryFilter is { Count: > 0 })
        {
            filterSet = new HashSet<string>(request.CategoryFilter.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.Ordinal);
        }

        IEnumerable<string[]> working = ds.Rows;
        if (filterSet is not null && filterSet.Count > 0)
            working = working.Where(r => filterSet.Contains(r[catIdx]));

        // Group + aggregate
        var grouped = working.GroupBy(r => r[catIdx], StringComparer.Ordinal);

        var items = new List<BarChartItem>();
        foreach (var g in grouped)
        {
            double value;

            if (agg == "COUNT")
            {
                value = g.Count();
            }
            else if (agg == "SUM")
            {
                double sum = 0;
                foreach (var r in g)
                {
                    if (!TryParseDouble(r[measIdx], out var v))
                        return BadRequest($"Non-numeric value in measure column '{request.Measure.Field}'.");
                    sum += v;
                }
                value = sum;
            }
            else // AVG
            {
                double sum = 0;
                int cnt = 0;
                foreach (var r in g)
                {
                    if (!TryParseDouble(r[measIdx], out var v))
                        return BadRequest($"Non-numeric value in measure column '{request.Measure.Field}'.");
                    sum += v;
                    cnt++;
                }
                value = cnt == 0 ? 0 : sum / cnt;
            }

            items.Add(new BarChartItem
            {
                Category = g.Key,
                Measure = value
            });
        }

        // Top N (выборка) — применяется ДО обычной сортировки, обычная сортировка "последняя"
        if (request.Top is not null)
        {
            if (request.Top.Count is null || request.Top.Count <= 0)
                return BadRequest("top.count must be a positive integer.");

            var topSort = (request.Top.Sort ?? "DESC").Trim().ToUpperInvariant();
            if (topSort is not ("ASC" or "DESC"))
                return BadRequest("top.sort must be ASC or DESC.");

            items = (topSort == "DESC"
                    ? items.OrderByDescending(x => x.Measure)
                    : items.OrderBy(x => x.Measure))
                .Take(request.Top.Count.Value)
                .ToList();
        }

        // Обычная сортировка (последняя)
        if (request.Sort is not null)
        {
            var field = (request.Sort.Field ?? "measure").Trim().ToLowerInvariant();
            var order = (request.Sort.Sort ?? "ASC").Trim().ToUpperInvariant();

            if (field is not ("measure" or "category"))
                return BadRequest("sort.field must be 'measure' or 'category'.");

            if (order is not ("ASC" or "DESC"))
                return BadRequest("sort.sort must be ASC or DESC.");

            if (field == "measure")
            {
                items = (order == "DESC" ? items.OrderByDescending(x => x.Measure) : items.OrderBy(x => x.Measure)).ToList();
            }
            else
            {
                items = (order == "DESC" ? items.OrderByDescending(x => x.Category, StringComparer.Ordinal) : items.OrderBy(x => x.Category, StringComparer.Ordinal)).ToList();
            }
        }

        // Conditional formatting
        if (request.ColorCondition is not null)
        {
            var color = (request.ColorCondition.Color ?? "").Trim().ToUpperInvariant();
            if (color is not ("RED" or "BLUE" or "MAGENTA"))
                return BadRequest("color_condition.color must be one of: RED, BLUE, MAGENTA.");

            var cmp = (request.ColorCondition.Comparison ?? "").Trim().ToUpperInvariant();
            if (cmp is not ("GT" or "LT" or "EQ"))
                return BadRequest("color_condition.comparison must be one of: GT, LT, EQ.");

            if (request.ColorCondition.Value is null)
                return BadRequest("color_condition.value must be an integer.");

            var threshold = (double)request.ColorCondition.Value.Value;

            foreach (var it in items)
            {
                var ok = cmp switch
                {
                    "GT" => it.Measure > threshold,
                    "LT" => it.Measure < threshold,
                    "EQ" => Math.Abs(it.Measure - threshold) < 1e-9,
                    _ => false
                };

                if (ok) it.Color = color;
            }
        }

        // Reference line correction (clamp to min..max)
        double? refLine = null;
        if (request.ReferenceLine is not null)
        {
            if (items.Count == 0)
            {
                refLine = null;
            }
            else
            {
                var min = items.Min(x => x.Measure);
                var max = items.Max(x => x.Measure);
                var raw = (double)request.ReferenceLine.Value;

                if (raw < min) refLine = min;
                else if (raw > max) refLine = max;
                else refLine = raw;
            }
        }

        return Ok(new BarChartResponse
        {
            Data = items,
            ReferenceLine = refLine
        });
    }

    private static bool TryParseDouble(string s, out double value)
    {
        s = s.Trim();

        // Invariant first
        if (double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value))
            return true;

        // ru-RU (на случай запятой)
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        if (double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, ru, out value))
            return true;

        // CurrentCulture fallback
        return double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value);
    }

}
public class DatasetUploadResponse
{
    [JsonPropertyName("datasetId")] public int DatasetId { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("categoryFields")] public List<string> CategoryFields { get; set; } = new();
    [JsonPropertyName("measureFields")] public List<string> MeasureFields { get; set; } = new();
}

public class BarChartItem
{
    [JsonPropertyName("category")] public string Category { get; set; } = null!;

    [JsonPropertyName("measure")] public double Measure { get; set; }

    [JsonPropertyName("color")] public string? Color { get; set; }
}

public class BarChartResponse
{
    [JsonPropertyName("data")] public List<BarChartItem> Data { get; set; } = new();

    [JsonPropertyName("reference_line")] public double? ReferenceLine { get; set; }
}
public class BarChartRequest
{
    [JsonPropertyName("category_field")] public string CategoryField { get; set; } = "";

    [JsonPropertyName("measure")] public MeasureRequest Measure { get; set; } = new();

    [JsonPropertyName("category_filter")] public List<string>? CategoryFilter { get; set; }

    [JsonPropertyName("top")] public TopNRequest? Top { get; set; }

    [JsonPropertyName("sort")] public SortRequest? Sort { get; set; }

    [JsonPropertyName("color_condition")] public ColorConditionRequest? ColorCondition { get; set; }

    [JsonPropertyName("reference_line")] public int? ReferenceLine { get; set; }
}

public class MeasureRequest
{
    [JsonPropertyName("field")] public string Field { get; set; } = "";
    [JsonPropertyName("aggregation")] public string Aggregation { get; set; } = "SUM";
}

public class TopNRequest
{
    [JsonPropertyName("count")] public int? Count { get; set; }
    [JsonPropertyName("sort")] public string? Sort { get; set; } // ASC/DESC
}

public class SortRequest
{
    [JsonPropertyName("field")] public string? Field { get; set; } // measure/category
    [JsonPropertyName("sort")] public string? Sort { get; set; }   // ASC/DESC
}

public class ColorConditionRequest
{
    [JsonPropertyName("color")] public string? Color { get; set; }         // RED/BLUE/MAGENTA
    [JsonPropertyName("comparison")] public string? Comparison { get; set; } // GT/LT/EQ
    [JsonPropertyName("value")] public int? Value { get; set; }
}

// ===== In-memory dataset store =====

internal sealed class Dataset
{
    public string[] Headers { get; }
    public List<string[]> Rows { get; }
    public string Hash { get; }

    private readonly Dictionary<string, int> _colIndex;

    public Dataset(string[] headers, List<string[]> rows, string hash)
    {
        Headers = headers;
        Rows = rows;
        Hash = hash;

        _colIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < headers.Length; i++)
            _colIndex[headers[i]] = i;
    }

    public bool TryGetColumnIndex(string name, out int idx) => _colIndex.TryGetValue(name, out idx);
}

internal static class DatasetStore
{
    private static int _nextId = 0;
    private static readonly ConcurrentDictionary<int, Dataset> _datasets = new();

    public static int Add(Dataset ds)
    {
        var id = Interlocked.Increment(ref _nextId);
        _datasets[id] = ds;
        return id;
    }

    public static bool TryGet(int id, out Dataset ds) => _datasets.TryGetValue(id, out ds!);

    public static bool TryFindByHash(string hash, out int datasetId)
    {
        foreach (var kv in _datasets)
        {
            if (string.Equals(kv.Value.Hash, hash, StringComparison.OrdinalIgnoreCase))
            {
                datasetId = kv.Key;
                return true;
            }
        }
        datasetId = 0;
        return false;
    }

    public static string ComputeSha256Hex(Stream s)
    {
        s.Position = 0;
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(s);
        s.Position = 0;
        return Convert.ToHexString(bytes);
    }
}

// ===== Minimal CSV parser (без NuGet) =====

internal sealed class CsvReadResult
{
    public List<string> Headers { get; } = new();
    public List<string[]> Rows { get; } = new();
}

internal static class CsvMiniParser
{
    public static CsvReadResult Read(TextReader reader)
    {
        var result = new CsvReadResult();

        string? line;

        // find first non-empty line as header
        while ((line = reader.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                var delimiter = DetectDelimiter(line);
                var header = ParseLine(line, delimiter);
                result.Headers.AddRange(header.Select(h => h.Trim()));

                // read rows with same delimiter
                while ((line = reader.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    var fields = ParseLine(line, delimiter);
                    for (int i = 0; i < fields.Length; i++)
                        fields[i] = fields[i].Trim();

                    result.Rows.Add(fields);
                }

                return result;
            }
        }

        return result;
    }

    private static char DetectDelimiter(string line)
    {
        // Choose delimiter that yields more fields (ignoring quoted separators)
        int commas = CountSepOutsideQuotes(line, ',');
        int semis = CountSepOutsideQuotes(line, ';');

        // default comma
        return semis > commas ? ';' : ',';
    }

    private static int CountSepOutsideQuotes(string line, char sep)
    {
        bool inQuotes = false;
        int count = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (!inQuotes && c == sep)
            {
                count++;
            }
        }
        return count;
    }

    private static string[] ParseLine(string line, char delimiter)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == delimiter)
                {
                    fields.Add(sb.ToString());
                    sb.Clear();
                }
                else if (c == '"')
                {
                    inQuotes = true;
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        fields.Add(sb.ToString());
        return fields.ToArray();
    }
}
