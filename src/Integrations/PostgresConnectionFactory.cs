using Npgsql;

namespace framework_backend;

public static class PostgresConnectionFactory
{
    public static async Task<NpgsqlConnection?> ConnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

            if (string.IsNullOrWhiteSpace(databaseUrl))
            {
                Console.WriteLine("PostgreSQL connection skipped: DATABASE_URL is not configured");
                return null;
            }

            string databaseConnectionString;

            if (Uri.TryCreate(databaseUrl, UriKind.Absolute, out var databaseUri) &&
                databaseUri.Scheme is "postgres" or "postgresql")
            {
                if (string.IsNullOrWhiteSpace(databaseUri.UserInfo))
                {
                    Console.WriteLine("PostgreSQL connection skipped: DATABASE_URL has no credentials");
                    return null;
                }

                var userInfo = databaseUri.UserInfo.Split(':', 2);

                if (userInfo.Length != 2)
                {
                    Console.WriteLine("PostgreSQL connection skipped: invalid DATABASE_URL credentials");
                    return null;
                }

                var connectionBuilder = new NpgsqlConnectionStringBuilder
                {
                    Host = databaseUri.Host,
                    Port = databaseUri.Port > 0 ? databaseUri.Port : 5432,
                    Database = databaseUri.AbsolutePath.Trim('/'),
                    Username = Uri.UnescapeDataString(userInfo[0]),
                    Password = Uri.UnescapeDataString(userInfo[1]),
                    SslMode = SslMode.Require
                };

                databaseConnectionString = connectionBuilder.ConnectionString;
            }
            else
            {
                databaseConnectionString = new NpgsqlConnectionStringBuilder(databaseUrl).ConnectionString;
            }

            var database = new NpgsqlConnection(databaseConnectionString);
            await database.OpenAsync(cancellationToken);
            return database;
        }
        catch (NpgsqlException exception)
        {
            Console.WriteLine($"PostgreSQL connection failed: {exception.Message}");
        }
        catch (ArgumentException exception)
        {
            Console.WriteLine($"PostgreSQL connection configuration is invalid: {exception.Message}");
        }
        catch (InvalidOperationException exception)
        {
            Console.WriteLine($"PostgreSQL connection configuration is invalid: {exception.Message}");
        }

        return null;
    }
}
