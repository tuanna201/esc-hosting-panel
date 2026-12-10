using System.Security.Cryptography;
using MySqlConnector;
namespace Esc.Panel.Data;
// Test-stage only. MariaDB DDL may commit implicitly; interrupted migrations require manual inspection.
public sealed class MariaDbMigrationRunner(string connectionString)
{
    public async Task ApplyAsync(string migrationDirectory, CancellationToken token = default)
    {
        var files = Directory.GetFiles(migrationDirectory, "*.sql").OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        if (files.Length == 0) throw new InvalidOperationException("No migrations found.");
        var migrations = new List<(string Name, string Hash, string Sql, string? ExecutionHash)>();
        var variantDirectory=Path.GetFullPath(migrationDirectory).TrimEnd(Path.DirectorySeparatorChar)+".variants";
        if(Directory.Exists(variantDirectory)&&(File.GetAttributes(variantDirectory)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidOperationException("Migration variants must be regular files.");
        var variants=Directory.Exists(variantDirectory)?Directory.GetFiles(variantDirectory,"*.sql").ToDictionary(p=>Path.GetFileName(p)!,StringComparer.Ordinal):new Dictionary<string,string>(StringComparer.Ordinal);
        if(variants.Keys.Any(n=>!files.Any(f=>Path.GetFileName(f)==n)))throw new InvalidOperationException("Unknown migration variant.");
        for (var i = 0; i < files.Length; i++)
        {
            var name = Path.GetFileName(files[i]);
            if (name.Length < 9 || name.Length > 128 || !name.StartsWith((i + 1).ToString("D3") + "_", StringComparison.Ordinal) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.')) || (File.GetAttributes(files[i]) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Migration names must be unique, sequential and regular files.");
            var bytes = await File.ReadAllBytesAsync(files[i], token);
            var hash=Convert.ToHexString(SHA256.HashData(bytes));
            string? executionHash=null;
            if(variants.TryGetValue(name,out var variant))
            {
                if((File.GetAttributes(variant)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Migration variant is not a regular file.");
                bytes=await File.ReadAllBytesAsync(variant,token);executionHash=Convert.ToHexString(SHA256.HashData(bytes));
            }
            migrations.Add((name,hash,System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'),executionHash));
        }
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var lockCmd = conn.CreateCommand();
        lockCmd.CommandText = "SELECT GET_LOCK(CONCAT('esc-panel-migrate:',DATABASE()), 0)";
        if (Convert.ToInt32(await lockCmd.ExecuteScalarAsync(token)) != 1) throw new InvalidOperationException("Another migration is running.");
        try
        {
            await using (var init = conn.CreateCommand()) {
                init.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_name VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY, checksum CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL, state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL, started_utc DATETIME(6) NOT NULL, completed_utc DATETIME(6) NULL) ENGINE=InnoDB";
                await init.ExecuteNonQueryAsync(token);
            }
            var applied = new Dictionary<string, (string Hash, string State)>(StringComparer.Ordinal);
            await using (var select = conn.CreateCommand()) {
                select.CommandText = "SELECT migration_name,checksum,state FROM schema_migrations";
                await using var reader = await select.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) applied.Add(reader.GetString(0), (reader.GetString(1), reader.GetString(2)));
            }
            if (applied.Count > migrations.Count) throw new InvalidOperationException("Database contains unknown migrations.");
            // Validate the entire applied prefix before executing any new DDL.
            for (var i = 0; i < applied.Count; i++)
            {
                var migration = migrations[i];
                if (!applied.TryGetValue(migration.Name, out var saved) || saved.State != "completed" || !string.Equals(saved.Hash, migration.Hash, StringComparison.Ordinal))
                    throw new InvalidOperationException("Migration history has a gap, changed checksum or interrupted step; manual inspection required.");
            }
            // Original source checksums remain immutable. A separately recorded variant
            // checksum identifies the exact compatible DDL executed for a new migration.
            await using(var initVariants=conn.CreateCommand())
            {
                initVariants.CommandText="CREATE TABLE IF NOT EXISTS schema_migration_variants(migration_name VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,execution_checksum CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,CONSTRAINT fk_migration_variant FOREIGN KEY(migration_name) REFERENCES schema_migrations(migration_name)) ENGINE=InnoDB";
                await initVariants.ExecuteNonQueryAsync(token);
            }
            await using(var checkVariants=conn.CreateCommand())
            {
                checkVariants.CommandText="SELECT migration_name,execution_checksum FROM schema_migration_variants";
                await using var r=await checkVariants.ExecuteReaderAsync(token);
                while(await r.ReadAsync(token))
                {
                    var m=migrations.FirstOrDefault(m=>m.Name==r.GetString(0));
                    if(m.ExecutionHash is null||m.ExecutionHash!=r.GetString(1))throw new InvalidOperationException("Migration execution variant checksum changed or is missing.");
                }
            }
            foreach (var migration in migrations.Skip(applied.Count))
            {
                await using (var record = conn.CreateCommand()) {
                    record.CommandText = "INSERT INTO schema_migrations (migration_name,checksum,state,started_utc) VALUES (@name,@hash,'applying',UTC_TIMESTAMP(6))";
                    record.Parameters.AddWithValue("@name", migration.Name); record.Parameters.AddWithValue("@hash", migration.Hash); await record.ExecuteNonQueryAsync(token);
                }
                if(migration.ExecutionHash is not null)
                {
                    await using var variant=conn.CreateCommand();variant.CommandText="INSERT INTO schema_migration_variants(migration_name,execution_checksum) VALUES(@name,@hash)";
                    variant.Parameters.AddWithValue("@name",migration.Name);variant.Parameters.AddWithValue("@hash",migration.ExecutionHash);await variant.ExecuteNonQueryAsync(token);
                }
                await using (var apply = conn.CreateCommand()) { apply.CommandText = migration.Sql; try { await apply.ExecuteNonQueryAsync(token); } catch (MySqlException ex) { throw new InvalidOperationException($"Migration {migration.Name} failed; inspect its applying marker before retrying.",ex); } }
                await using (var finish = conn.CreateCommand()) {
                    finish.CommandText = "UPDATE schema_migrations SET state='completed',completed_utc=UTC_TIMESTAMP(6) WHERE migration_name=@name AND state='applying'";
                    finish.Parameters.AddWithValue("@name", migration.Name);
                    if (await finish.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Migration record changed unexpectedly.");
                }
            }
        }
        finally {
            await using var release = conn.CreateCommand(); release.CommandText = "SELECT RELEASE_LOCK(CONCAT('esc-panel-migrate:',DATABASE()))";
            try { await release.ExecuteScalarAsync(CancellationToken.None); } catch (MySqlException) { }
        }
    }
}
