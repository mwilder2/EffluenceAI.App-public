using EffluenceAI.App.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EffluenceAI.App.Data
{
    public class Repository
    {
        // --- Schema bootstrap ---
        public async Task EnsureSchemaAsync()
        {
            using var db = new EffDb();
            // If you have migrations, prefer MigrateAsync(); fall back to EnsureCreated().
            try { await db.Database.MigrateAsync(); }
            catch { await db.Database.EnsureCreatedAsync(); }
        }

        // --- Sensors ---
        public async Task<Sensor?> GetSensorAsync(string name)
        {
            using var db = new EffDb();
            return await db.Sensors.AsNoTracking()
                                   .FirstOrDefaultAsync(s => s.Name == name);
        }

        /// <summary>Create sensor if missing; returns the entity (tracked in this context).</summary>
        private static async Task<Sensor> GetOrCreateSensorAsync(EffDb db, string name)
        {
            var s = await db.Sensors.FirstOrDefaultAsync(x => x.Name == name);
            if (s != null) return s;

            s = new Sensor { Name = name };
            db.Sensors.Add(s);
            await db.SaveChangesAsync();
            return s;
        }

        public async Task UpdateLimitsAsync(string name, double lower, double upper)
        {
            using var db = new EffDb();
            var s = await db.Sensors.FirstOrDefaultAsync(x => x.Name == name);
            if (s == null) return; // optional: create instead
            s.LowerLimit = lower;
            s.UpperLimit = upper;
            await db.SaveChangesAsync();
        }

        // --- Readings ---
        public async Task<(double? value, DateTime? tsUtc)> GetLatestAsync(string sensorName)
        {
            using var db = new EffDb();
            var s = await db.Sensors.AsNoTracking().FirstOrDefaultAsync(x => x.Name == sensorName);
            if (s == null) return (null, null);

            var r = await db.Readings.AsNoTracking()
                        .Where(x => x.SensorId == s.Id)
                        .OrderByDescending(x => x.TsUtc)
                        .Select(x => new { x.Value, x.TsUtc })
                        .FirstOrDefaultAsync();

            return r is null ? (null, null)
                             : (r.Value, DateTime.SpecifyKind(r.TsUtc, DateTimeKind.Utc));
        }

        /// <summary>
        /// Gets a time-ordered series since fromUtc. Optional downsample to cap points for plotting speed.
        /// </summary>
        public async Task<List<(DateTime tsUtc, double value)>> GetSeriesAsync(
            string sensorName, DateTime fromUtc, int? maxPoints = null)
        {
            using var db = new EffDb();
            var s = await db.Sensors.AsNoTracking().FirstOrDefaultAsync(x => x.Name == sensorName);
            if (s == null) return new();

            var rows = await db.Readings.AsNoTracking()
                        .Where(x => x.SensorId == s.Id && x.TsUtc >= fromUtc)
                        .OrderBy(x => x.TsUtc)
                        .Select(x => new { x.TsUtc, x.Value })
                        .ToListAsync();

            var list = rows.Select(r => (DateTime.SpecifyKind(r.TsUtc, DateTimeKind.Utc), r.Value)).ToList();
            return (maxPoints.HasValue && list.Count > maxPoints.Value)
                ? Downsample(list, maxPoints.Value)
                : list;
        }

        private static List<(DateTime tsUtc, double value)> Downsample(List<(DateTime tsUtc, double value)> src, int max)
        {
            if (max <= 0 || src.Count <= max) return src;
            var step = (double)src.Count / max;
            var dst = new List<(DateTime, double)>(max);
            for (int i = 0; i < max; i++)
            {
                dst.Add(src[(int)Math.Round(i * step)]);
            }
            return dst;
        }

        /// <summary>
        /// Fast bulk insert with SQLite upsert semantics.
        /// Requires a unique index on (SensorId, TsUtc).
        /// Returns the number of rows actually inserted.
        /// </summary>
        public async Task<int> InsertReadingsAsync(string sensorName, IEnumerable<(DateTime tsUtc, double value)> rows)
        {
            using var db = new EffDb();
            var sensor = await GetOrCreateSensorAsync(db, sensorName);

            // Open the underlying connection and transact for speed.
            await db.Database.OpenConnectionAsync();
            using var tx = await db.Database.BeginTransactionAsync();

            var conn = (SqliteConnection)db.Database.GetDbConnection();
            using var cmd = conn.CreateCommand();

            // Parameterized INSERT … ON CONFLICT DO NOTHING (SQLite)
            // AFTER
            cmd.CommandText = @"
            INSERT INTO Readings (SensorId, TsUtc, Value, QualityFlag)
            VALUES ($sid, $ts, $val, $qf)
            ON CONFLICT(SensorId, TsUtc) DO NOTHING;";

            var pSid = cmd.CreateParameter(); pSid.ParameterName = "$sid"; pSid.Value = sensor.Id;
            var pTs = cmd.CreateParameter(); pTs.ParameterName = "$ts";
            var pVal = cmd.CreateParameter(); pVal.ParameterName = "$val";
            var pQf = cmd.CreateParameter(); pQf.ParameterName = "$qf"; pQf.Value = "ok";

            cmd.Parameters.Add(pSid);
            cmd.Parameters.Add(pTs);
            cmd.Parameters.Add(pVal);
            cmd.Parameters.Add(pQf);

            int inserted = 0;
            foreach (var (ts, val) in rows)
            {
                // Ensure UTC
                var utc = ts.Kind == DateTimeKind.Utc ? ts : ts.ToUniversalTime();
                pTs.Value = utc;
                pVal.Value = val;

                inserted += await cmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return inserted;
        }
    }
}
