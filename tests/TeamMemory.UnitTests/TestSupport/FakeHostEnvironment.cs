using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace TeamMemory.UnitTests.TestSupport;

internal sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "team-memory-tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
