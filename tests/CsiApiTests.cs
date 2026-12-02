using System.Diagnostics;
using Xunit;

namespace CsiMcp.Tests;

public sealed class CsiApiTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-api-");

    public void Dispose() => _folder.Delete(recursive: true);

    // Stand-ins with distinct, real file versions: the runtime's core library (8.x) and xunit (2.x).
    private string Install(string name, string source)
    {
        string root = Directory.CreateDirectory(Path.Combine(_folder.FullName, name)).FullName;
        File.Copy(source, Path.Combine(root, "CSiAPIv1.dll"));
        return root;
    }

    private static readonly string Newer = typeof(object).Assembly.Location;
    private static readonly string Older = typeof(FactAttribute).Assembly.Location;

    [Fact]
    public void NewestInstalledApiIsChosen()
    {
        Assert.True(FileVersionInfo.GetVersionInfo(Newer).FileMajorPart > FileVersionInfo.GetVersionInfo(Older).FileMajorPart);
        string older = Install("ETABS 22", Older), newer = Install("SAP2000 27", Newer);
        string empty = Directory.CreateDirectory(Path.Combine(_folder.FullName, "SAFE 22")).FullName;

        Assert.Equal(Path.Combine(newer, "CSiAPIv1.dll"), CsiApi.Locate(null, [older, empty, newer]));
    }

    [Fact]
    public void ExplicitPathWinsAndIsNotSilentlyReplaced()
    {
        string installed = Install("ETABS 23", Newer);
        string chosen = Path.Combine(Install("custom", Older), "CSiAPIv1.dll");

        Assert.Equal(chosen, CsiApi.Locate(chosen, [installed]));
        Assert.Null(CsiApi.Locate(Path.Combine(_folder.FullName, "missing.dll"), [installed]));
    }

    // Tool schemas expose the mirrors; CSI receives its own enums. Names and values must stay identical.
    private static void AssertMirrors<TMirror, TCsi>(Func<TMirror, TCsi> toCsi)
        where TMirror : struct, Enum where TCsi : struct, Enum
    {
        Assert.Equal(Enum.GetNames<TCsi>(), Enum.GetNames<TMirror>());
        foreach (TMirror value in Enum.GetValues<TMirror>())
            Assert.Equal(value.ToString(), toCsi(value).ToString());
    }

    [Fact]
    public void EnumsMirrorCsiExactly()
    {
        AssertMirrors<Units, CSiAPIv1.eUnits>(CsiEnums.ToCsi);
        AssertMirrors<FrameType2D, CSiAPIv1.e2DFrameType>(CsiEnums.ToCsi);
        AssertMirrors<FrameType3D, CSiAPIv1.e3DFrameType>(CsiEnums.ToCsi);
    }

    [Fact]
    public void NoInstallationMeansNoApi() =>
        Assert.Null(CsiApi.Locate(null, [_folder.FullName]));
}
