using System.ComponentModel.DataAnnotations;

namespace EffluenceAI.App.Models
{
    public class Sensor
    {
        public int Id { get; set; }

        [Required, MaxLength(128)]
        public string Name { get; set; } = "PH-001";   // keep your default

        [MaxLength(64)]
        public string Type { get; set; } = "pH";

        public double LowerLimit { get; set; } = 6.5;
        public double UpperLimit { get; set; } = 8.3;

        [MaxLength(16)]
        public string Unit { get; set; } = "SU";

        public List<Reading> Readings { get; set; } = new();
    }
}
