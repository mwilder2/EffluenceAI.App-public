using EffluenceAI.App.Data;
using System.Windows;

namespace EffluenceAI.App
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DbInitializer.EnsureCreatedAndSeed();
        }
    }
}
