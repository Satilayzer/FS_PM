using System.Text.Json;
using Npgsql;

Console.WriteLine("PostgreSQL + Open-Meteo демо");

static async Task MainLoopAsync()
{
    // Зчитуємо параметри підключення від користувача (з дефолтами)
    Console.Write("Host (за замовчуванням localhost): ");
    var host = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(host)) host = "localhost";

    Console.Write("Port (за замовчуванням 5432): ");
    var portStr = Console.ReadLine();
    if (!int.TryParse(portStr, out var port)) port = 5432;

    Console.Write("User (за замовчуванням postgres): ");
    var user = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(user)) user = "postgres";

    Console.Write("Password (за замовчуванням postgres): ");
    var password = ReadPasswordOrDefault("postgres");

    var adminCs = BuildConnectionString(host, port, user, password, "postgres");
    var targetDb = "FS_PM";
    var appCs = await EnsureDatabaseAndTablesAsync(adminCs, targetDb);

    while (true)
    {
        Console.WriteLine();
        Console.WriteLine("Меню:");
        Console.WriteLine("1) Виконати запит до Open-Meteo та зберегти результат у PostgreSQL");
        Console.WriteLine("2) Показати список записів з БД");
        Console.WriteLine("3) Показати детально один запис (включаючи повний JSON)");
        Console.WriteLine("0) Вихід");
        Console.Write("Ваш вибір: ");
        var choice = Console.ReadLine();

        switch (choice)
        {
            case "1":
                await DoApiRequestAsync(appCs);
                break;
            case "2":
                await ListDbEntriesAsync(appCs);
                break;
            case "3":
                await ShowEntryDetailsAsync(appCs);
                break;
            case "0":
                return;
            default:
                Console.WriteLine("Невірний вибір.");
                break;
        }
    }
}

static string BuildConnectionString(string host, int port, string user, string password, string database)
{
    var builder = new NpgsqlConnectionStringBuilder
    {
        Host = host,
        Port = port,
        Username = user,
        Password = password,
        Database = database,
        // Підтримка SSL за потреби:
        // SslMode = SslMode.Require,
        // TrustServerCertificate = true
    };
    return builder.ConnectionString;
}

static string ReadPasswordOrDefault(string defaultPassword)
{
    var input = ReadHidden();
    if (string.IsNullOrEmpty(input)) return defaultPassword;
    return input;

    static string ReadHidden()
    {
        var pwd = string.Empty;
        ConsoleKeyInfo key;
        do
        {
            key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (pwd.Length > 0)
                {
                    pwd = pwd[..^1];
                    Console.Write("\b \b");
                }
            }
            else
            {
                pwd += key.KeyChar;
                Console.Write("*");
            }
        } while (true);
        Console.WriteLine();
        return pwd;
    }
}

static async Task<string> EnsureDatabaseAndTablesAsync(string adminConnectionString, string targetDatabase)
{
    // 1) Перевіримо/створимо БД FS_PM
    await using (var conn = new NpgsqlConnection(adminConnectionString))
    {
        await conn.OpenAsync();

        var exists = false;
        await using (var cmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @db", conn))
        {
            cmd.Parameters.AddWithValue("db", targetDatabase);
            var obj = await cmd.ExecuteScalarAsync();
            exists = obj != null;
        }

        if (!exists)
        {
            Console.WriteLine($"Базу даних \"{targetDatabase}\" не знайдено. Створюю...");
            await using var createCmd = new NpgsqlCommand($@"CREATE DATABASE ""{targetDatabase}"" WITH ENCODING 'UTF8';", conn);
            await createCmd.ExecuteNonQueryAsync();
            Console.WriteLine("Базу створено.");
        }
    }

    // 2) Створимо таблицю ApiResponses у FS_PM (якщо її немає)
    var appCs = new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = targetDatabase }.ConnectionString;

    await using (var conn = new NpgsqlConnection(appCs))
    {
        await conn.OpenAsync();
        var ddl = @"
CREATE TABLE IF NOT EXISTS public.""ApiResponses""(
    ""Id"" BIGSERIAL PRIMARY KEY,
    ""Timestamp"" TIMESTAMPTZ NOT NULL,
    ""RequestUrl"" TEXT NOT NULL,
    ""Parameters"" JSONB NOT NULL,
    ""ResponseJson"" JSONB NOT NULL
);";
        await using var cmd = new NpgsqlCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    return appCs;
}

static async Task DoApiRequestAsync(string connectionString)
{
    Console.WriteLine();
    Console.WriteLine("Введіть параметри для Open-Meteo:");
    Console.Write("Latitude (за замовчуванням 50.45 для Києва): ");
    var latStr = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(latStr)) latStr = "50.45";

    Console.Write("Longitude (за замовчуванням 30.52 для Києва): ");
    var lonStr = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(lonStr)) lonStr = "30.52";

    Console.Write("Hourly параметр (наприклад: temperature_2m, relative_humidity_2m; за замовчуванням temperature_2m): ");
    var hourly = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(hourly)) hourly = "temperature_2m";

    Console.Write("Кількість днів прогнозу (1–3; за замовчуванням 1): ");
    var daysStr = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(daysStr)) daysStr = "1";

    var url = $"https://api.open-meteo.com/v1/forecast?latitude={Uri.EscapeDataString(latStr)}&longitude={Uri.EscapeDataString(lonStr)}&hourly={Uri.EscapeDataString(hourly)}&forecast_days={Uri.EscapeDataString(daysStr)}";

    Console.WriteLine($"Запит: {url}");
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    string json;
    try
    {
        json = await http.GetStringAsync(url);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Помилка HTTP: {ex.Message}");
        return;
    }

    PrintSummary(json, hourly);

    var timestamp = DateTimeOffset.UtcNow;
    var parametersJson = JsonSerializer.Serialize(new
    {
        latitude = latStr,
        longitude = lonStr,
        hourly,
        forecast_days = daysStr
    });

    await using (var conn = new NpgsqlConnection(connectionString))
    {
        await conn.OpenAsync();
        const string sql = @"
INSERT INTO public.""ApiResponses"" (""Timestamp"", ""RequestUrl"", ""Parameters"", ""ResponseJson"")
VALUES (@ts, @url, CAST(@p AS JSONB), CAST(@json AS JSONB));";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("ts", timestamp);
        cmd.Parameters.AddWithValue("url", url);
        cmd.Parameters.AddWithValue("p", parametersJson);
        cmd.Parameters.AddWithValue("json", json);
        await cmd.ExecuteNonQueryAsync();
    }

    Console.WriteLine("Відповідь збережено у PostgreSQL (FS_PM.public.\"ApiResponses\").");

    Console.Write("Показати повний JSON відповіді? (y/N): ");
    var showRaw = Console.ReadLine();
    if (showRaw?.Trim().ToLowerInvariant() == "y")
    {
        Console.WriteLine("----- RAW JSON START -----");
        Console.WriteLine(json);
        Console.WriteLine("----- RAW JSON END -----");
    }
}

static void PrintSummary(string json, string hourlyKey)
{
    try
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var timezone = root.TryGetProperty("timezone", out var tz) ? tz.GetString() : "(невідомо)";

        string[]? times = null;
        double[]? values = null;

        if (root.TryGetProperty("hourly", out var hourlyNode) && hourlyNode.ValueKind == JsonValueKind.Object)
        {
            if (hourlyNode.TryGetProperty("time", out var timeArr) && timeArr.ValueKind == JsonValueKind.Array)
            {
                var list = new System.Collections.Generic.List<string>();
                foreach (var t in timeArr.EnumerateArray())
                    list.Add(t.GetString() ?? "");
                times = list.ToArray();
            }

            if (hourlyNode.TryGetProperty(hourlyKey, out var valArr) && valArr.ValueKind == JsonValueKind.Array)
            {
                var list = new System.Collections.Generic.List<double>();
                foreach (var v in valArr.EnumerateArray())
                {
                    if (v.TryGetDouble(out var d)) list.Add(d);
                }
                values = list.ToArray();
            }
        }

        Console.WriteLine();
        Console.WriteLine("Коротке резюме:");
        Console.WriteLine($"Timezone: {timezone}");
        Console.WriteLine($"Hourly ключ: {hourlyKey}");
        Console.WriteLine($"Кількість точок: {(values?.Length ?? 0)}");

        if (times != null && values != null)
        {
            var count = Math.Min(5, Math.Min(times.Length, values.Length));
            for (int i = 0; i < count; i++)
            {
                Console.WriteLine($"  {times[i]} => {values[i]}");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Не вдалося розібрати відповідь: {ex.Message}");
    }
}

static async Task ListDbEntriesAsync(string connectionString)
{
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();

    const string sql = @"SELECT ""Id"", ""Timestamp"", ""Parameters""::text FROM public.""ApiResponses"" ORDER BY ""Id"" DESC LIMIT 50;";
    await using var cmd = new NpgsqlCommand(sql, conn);
    await using var reader = await cmd.ExecuteReaderAsync();

    Console.WriteLine();
    Console.WriteLine("Останні записи (Id | Timestamp | Parameters):");
    while (await reader.ReadAsync())
    {
        var id = reader.GetInt64(0);
        var ts = reader.GetDateTime(1).ToString("o");
        var p = reader.GetString(2);
        Console.WriteLine($"{id} | {ts} | {p}");
    }
}

static async Task ShowEntryDetailsAsync(string connectionString)
{
    Console.Write("Введіть Id запису: ");
    var idStr = Console.ReadLine();
    if (!long.TryParse(idStr, out var id))
    {
        Console.WriteLine("Невірний Id.");
        return;
    }

    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();

    const string sql = @"
SELECT ""Id"", ""Timestamp"", ""RequestUrl"", ""Parameters""::text, ""ResponseJson""::text
FROM public.""ApiResponses""
WHERE ""Id"" = @id;";
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("id", id);

    await using var reader = await cmd.ExecuteReaderAsync();
    if (await reader.ReadAsync())
    {
        Console.WriteLine();
        Console.WriteLine($"Id: {reader.GetInt64(0)}");
        Console.WriteLine($"Timestamp: {reader.GetDateTime(1):o}");
        Console.WriteLine($"URL: {reader.GetString(2)}");
        Console.WriteLine($"Parameters: {reader.GetString(3)}");
        Console.WriteLine("----- RAW JSON START -----");
        Console.WriteLine(reader.GetString(4));
        Console.WriteLine("----- RAW JSON END -----");
    }
    else
    {
        Console.WriteLine("Запис не знайдено.");
    }
}

// Запуск
await MainLoopAsync();
