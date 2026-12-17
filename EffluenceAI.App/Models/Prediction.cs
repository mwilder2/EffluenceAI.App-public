using System.ComponentModel.DataAnnotations;

namespace EffluenceAI.App.Models
{
    public class Prediction
    {
        public int Id { get; set; }

        [Required]
        public int SensorId { get; set; }

        [Required]
        public DateTime TsUtc { get; set; } = DateTime.UtcNow;

        public int HorizonMin { get; set; } = 60; // minutes
        public double BreachProb { get; set; }    // 0..1
        public double EtaMinutes { get; set; }    // -1 = none
        [MaxLength(32)]
        public string ModelVersion { get; set; } = "v0.1";

        public Sensor? Sensor { get; set; }
    }
}
