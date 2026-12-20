using unlockfps_terraria.Services;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class GameLocatorServiceTests
{
    [Fact]
    public void ParseSteamLibraryFoldersContent_ExtractsAndUnescapesPaths()
    {
        const string vdf = """
            "libraryfolders"
            {
            	"0"
            	{
            		"path"		"C:\\Program Files (x86)\\Steam"
            		"label"		""
            	}
            	"1"
            	{
            		"path"		"D:\\SteamLibrary"
            		"apps"
            		{
            			"105600"		"123456"
            		}
            	}
            }
            """;

        IReadOnlyList<string> paths = GameLocatorService.ParseSteamLibraryFoldersContent(vdf);

        Assert.Equal(2, paths.Count);
        Assert.Equal(@"C:\Program Files (x86)\Steam", paths[0]);
        Assert.Equal(@"D:\SteamLibrary", paths[1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no paths here")]
    [InlineData("\"libraryfolders\" { \"0\" { \"path\" \"\" } }")]
    public void ParseSteamLibraryFoldersContent_ReturnsEmptyForMissingOrBlankPaths(string text)
    {
        Assert.Empty(GameLocatorService.ParseSteamLibraryFoldersContent(text));
    }

    [Fact]
    public void IsValidGamePath_RequiresExistingExe()
    {
        string exe = Path.Combine(Path.GetTempPath(), $"tfps-test-{Guid.NewGuid():N}.exe");
        string txt = Path.ChangeExtension(exe, ".txt");
        try
        {
            File.WriteAllText(exe, "");
            File.WriteAllText(txt, "");

            Assert.False(GameLocatorService.IsValidGamePath(null));
            Assert.False(GameLocatorService.IsValidGamePath(""));
            Assert.False(GameLocatorService.IsValidGamePath(exe + ".missing"));
            Assert.False(GameLocatorService.IsValidGamePath(txt));
            Assert.True(GameLocatorService.IsValidGamePath(exe));
        }
        finally
        {
            try { File.Delete(exe); } catch { }
            try { File.Delete(txt); } catch { }
        }
    }
}
