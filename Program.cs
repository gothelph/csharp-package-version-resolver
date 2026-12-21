using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length != 1 || args[0] is "-h" or "--help")
{
    Console.WriteLine("dotnet run -- catalog.json");
    return args.Length == 1 ? 0 : 2;
}

try
{
    using var source = File.OpenRead(args[0]);
    var catalog = JsonSerializer.Deserialize<Catalog>(source, JsonSerializerOptions.Web)
        ?? throw new InvalidDataException("Ожидается каталог пакетов в JSON.");
    var solution = new Resolver(catalog).Find();
    if (solution is null)
    {
        Console.Error.WriteLine("Совместимого набора версий нет.");
        return 1;
    }
    Console.WriteLine(JsonSerializer.Serialize(solution, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                              JsonException or InvalidDataException or InvalidOperationException)
{
    Console.Error.WriteLine($"Ошибка каталога — {error.Message}");
    return 2;
}

sealed record Catalog(Dictionary<string, ReleaseRow[]> Packages, Dictionary<string, LimitRow> Root);
sealed record ReleaseRow(string Version, Dictionary<string, LimitRow>? Depends);
sealed record LimitRow(string? Min, string? Before);
sealed record Limit(Version? Min, Version? Before)
{
    public bool Allows(Version value) => (Min is null || value >= Min) && (Before is null || value < Before);
}
sealed record Release(Version Version, Dictionary<string, Limit> Depends);

sealed class Resolver
{
    private const int SearchBudget = 25_000;
    private readonly Dictionary<string, Release[]> packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Limit> root;
    private readonly Dictionary<string, Release> selected = new(StringComparer.Ordinal);
    private int states;

    public Resolver(Catalog catalog)
    {
        if (catalog.Packages is null || catalog.Packages.Count > 128 ||
            catalog.Root is not { Count: >= 1 and <= 128 })
            throw new InvalidDataException("Нужны доступные пакеты и хотя бы одна корневая зависимость.");
        root = ParseLimits(catalog.Root);
        foreach (var (name, rows) in catalog.Packages)
        {
            CheckName(name);
            if (rows is not { Length: >= 1 and <= 64 })
                throw new InvalidDataException($"У пакета {name} должно быть от 1 до 64 версий.");
            var releases = rows.Select(row => row is null
                ? throw new InvalidDataException($"Пустая запись пакета {name}.")
                : new Release(ParseVersion(row.Version), ParseLimits(row.Depends ?? [])))
                .OrderByDescending(release => release.Version).ToArray();
            if (releases.Select(item => item.Version).Distinct().Count() != releases.Length)
                throw new InvalidDataException($"В каталоге {name} повторяется версия.");
            packages.Add(name, releases);
        }
    }

    public SortedDictionary<string, string>? Find()
    {
        if (!Search())
            return null;
        var solution = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, release) in selected)
            solution.Add(name, release.Version.ToString(3));
        return solution;
    }

    private bool Search()
    {
        if (++states > SearchBudget)
            throw new InvalidOperationException("Перебор достиг лимита в 25000 состояний.");

        var constraints = new Dictionary<string, List<Limit>>(StringComparer.Ordinal);
        Add(root);
        foreach (var item in selected.Values)
            Add(item.Depends);

        string? next = null;
        Release[]? candidates = null;
        foreach (var (name, limits) in constraints.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (selected.TryGetValue(name, out var chosen))
            {
                if (limits.Any(limit => !limit.Allows(chosen.Version)))
                    return false;
                continue;
            }
            if (!packages.TryGetValue(name, out var available))
                return false;

            var choices = available.Where(item => limits.All(limit => limit.Allows(item.Version))).ToArray();
            if (choices.Length == 0)
                return false;
            if (candidates is null || choices.Length < candidates.Length)
            {
                next = name;
                candidates = choices;
            }
        }

        if (next is null)
            return true;
        foreach (var candidate in candidates!)
        {
            selected.Add(next, candidate);
            if (Search())
                return true;
            selected.Remove(next);
        }
        return false;

        void Add(Dictionary<string, Limit> source)
        {
            foreach (var (name, limit) in source)
            {
                if (!constraints.TryGetValue(name, out var limits))
                    constraints[name] = limits = [];
                limits.Add(limit);
            }
        }
    }

    private static Dictionary<string, Limit> ParseLimits(Dictionary<string, LimitRow> rows)
    {
        if (rows.Count > 128)
            throw new InvalidDataException("Слишком много зависимостей.");
        var result = new Dictionary<string, Limit>(StringComparer.Ordinal);
        foreach (var (name, row) in rows)
        {
            CheckName(name);
            if (row is null)
                throw new InvalidDataException($"Не указан диапазон для {name}.");
            var min = row.Min is null ? null : ParseVersion(row.Min);
            var before = row.Before is null ? null : ParseVersion(row.Before);
            if (min is not null && before is not null && min >= before)
                throw new InvalidDataException($"Пустой диапазон версий для {name}.");
            result.Add(name, new Limit(min, before));
        }
        return result;
    }

    private static void CheckName(string name)
    {
        if (name.Length is < 1 or > 64 ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new InvalidDataException($"Некорректное имя пакета {name}.");
    }

    private static Version ParseVersion(string? text) =>
        Version.TryParse(text, out var value) && value.Build >= 0 && value.Revision < 0 &&
        value.ToString(3) == text ? value
        : throw new InvalidDataException($"Ожидается числовая версия из трёх частей. Получено {text}.");
}
