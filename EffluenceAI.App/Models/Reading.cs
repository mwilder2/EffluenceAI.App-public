using System.ComponentModel.DataAnnotations;

namespace EffluenceAI.App.Models
{
    public class Reading
    {
        public int Id { get; set; }

        [Required]
        public int SensorId { get; set; }
        public Sensor? Sensor { get; set; }

        [Required]
        public DateTime TsUtc { get; set; }   // we normalize to UTC in repo/db

        [Required]
        public double Value { get; set; }

        [MaxLength(16)]
        public string QualityFlag { get; set; } = "ok";
    }
}
