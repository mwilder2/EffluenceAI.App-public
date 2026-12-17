using EffluenceAI.App.Models;

namespace EffluenceAI.App.Data
{
    public static class DbInitializer
    {
        /// <summary>
        /// Create DB & schema if missing, then seed a few default sensors (idempotent).
        /// Use EnsureCreated now; switch to Migrate when you introduce migrations.
        /// </summary>
        public static void EnsureCreatedAndSeed()
        {
            using var db = new EffDb();

            // Create schema if not present
            db.Database.EnsureCreated();

            // Seed only if empty (simple idempotence)
            if (!db.Sensors.Any())
            {
                db.Sensors.AddRange(
                    new Sensor { Name = "PH-001", Type = "pH", LowerLimit = 6.5, UpperLimit = 8.3, Unit = "SU" },
                    new Sensor { Name = "TSS-001", Type = "TSS", LowerLimit = 0, UpperLimit = 1000, Unit = "mg/L" },
                    new Sensor { Name = "TEMP-001", Type = "temperature", LowerLimit = 0, UpperLimit = 40, Unit = "°C" }
                );
                db.SaveChanges();
            }
        }
    }
}