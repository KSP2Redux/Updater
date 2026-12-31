using System.Reflection;
using System.Text;
using System.IO.Compression;
using Avalonia.Controls;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;
using Mono.Cecil;
using Moq;
using MsBox.Avalonia.Enums;
using Testably.Abstractions.Testing;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Ksp2Redux.Tools.Launcher.Tests;

public static class TestHelpers
{
    // A system command copied into an app can be killed by macOS before it runs.
    // Use the signed apphost that this test build already produced instead.
    internal static Dictionary<string, byte[]> MacPlayerFiles()
    {
        const string root = "KSP2.app/Contents/MacOS/";
        return new()
        {
            [root + "Kerbal Space Program 2"] = Read("AppHost"),
            [root + "MockGame.dll"] = Read("MockGame.exe"),
            [root + "MockGame.runtimeconfig.json"] = Read("RuntimeConfig"),
            [root + "MockGame.deps.json"] = Read("Dependencies")
        };

        static byte[] Read(string name)
        {
            using var stream = typeof(TestHelpers).Assembly.GetManifestResourceStream("Ksp2Redux.Tools.Launcher.Tests.MockGame." + name)
                ?? throw new InvalidOperationException($"Missing Mac test player resource {name}.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    internal static IZipArchive LegacyGameArchive()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var game = archive.CreateEntry("KSP2_x64.exe").Open())
                game.Write("original"u8);
            using var assembly = archive.CreateEntry("KSP2_x64_Data/Managed/Assembly-CSharp.dll").Open();
            assembly.Write("game code"u8);
        }
        stream.Position = 0;
        return new ZipArchiveWrapper(new ZipArchive(stream, ZipArchiveMode.Read));
    }

    internal static void InterruptLegacyRestore(MockFileSystem fs, Mock<IZipFileService> zip, string root,
        bool deletedConfig = false, bool includeExe = true)
    {
        var archives = new ZipFileService(fs);
        string archive = fs.Path.Combine(root, "uninstall.zip");
        using (var output = fs.File.Create(archive))
        using (var snapshot = archives.NewArchive(output, ZipArchiveMode.Create, false))
        {
            void Add(string path, string content)
            {
                using var writer = new StreamWriter(snapshot.CreateEntry(path).Open());
                writer.Write(content);
            }
            if (includeExe) Add("KSP2_x64.exe", "original");
            Add(@"KSP2_x64_Data\Managed\Assembly-CSharp.dll", "game code");
            Add("Redux/Config/settings.json", "old");
        }
        zip.Setup(z => z.NewArchive(It.IsAny<Stream>(), It.IsAny<ZipArchiveMode>(), It.IsAny<bool>()))
            .Returns((Stream input, ZipArchiveMode mode, bool leaveOpen) => archives.NewArchive(input, mode, leaveOpen));
        zip.Setup(z => z.OpenRead(archive)).Returns(() => archives.NewArchive(fs.File.OpenRead(archive), ZipArchiveMode.Read, false));
        // The production extractor uses native disk. Copy the real ZIP entries to the virtual disk instead.
        zip.Setup(z => z.ExtractToDirectory(It.IsAny<IZipArchive>(), root, true))
            .Callback((IZipArchive snapshot, string destination, bool _) =>
            {
                foreach (var entry in snapshot.Entries)
                {
                    string path = fs.Path.Combine(destination, entry.FullName);
                    fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!);
                    using var input = entry.Open();
                    using var output = fs.File.Create(path);
                    input.CopyTo(output);
                }
            });
        string streaming = fs.Path.Combine(root, "KSP2_x64_Data", "StreamingAssets");
        fs.Directory.CreateDirectory(streaming);
        fs.File.WriteAllText(fs.Path.Combine(streaming, "game.bundle"), "original bundle");
        string parked = fs.Path.Combine(root, "UninstallTemp", deletedConfig ? "Missing/Redux/Config" : "Redux/Config");
        fs.Directory.CreateDirectory(parked);
        if (!deletedConfig)
            fs.File.WriteAllText(fs.Path.Combine(parked, "settings.json"), "current");
        fs.File.Delete(fs.Path.Combine(root, "KSP2_x64.exe"));
    }

    public static (ModuleDefinition module, TypeDefinition type) GenerateMockVersionID(params List<(string name, string? value)> fields)
    {
        AssemblyDefinition? assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("MockAssembly", new Version(1, 0, 0, 0)),
            "MockModule", ModuleKind.Dll);
        ModuleDefinition? module = assembly.MainModule;

        TypeDefinition versionIDType = new(
            "", "VersionID",
            TypeAttributes.Public | TypeAttributes.Class,
            module.TypeSystem.Object);

        foreach (var fieldData in fields)
        {
            FieldDefinition field = new(
                fieldData.name,
                FieldAttributes.Public |
                FieldAttributes.Static |
                FieldAttributes.Literal |
                FieldAttributes.HasDefault,
                module.TypeSystem.String)
            {
                Constant = fieldData.value
            };
            versionIDType.Fields.Add(field);
        }

        module.Types.Add(versionIDType);
        return (module, versionIDType);
    }

    public static void MockKsp2StockSteamInstall()
    {
        TestAppBuilder.EnvironmentProvider.SetFolderPath(Environment.SpecialFolder.LocalApplicationData, @"C:\AppDataLocal");
        TestAppBuilder.FileSystem.Directory.CreateDirectory(@"C:\AppDataLocal");
        TestAppBuilder.FileSystem.Directory.CreateDirectory(TestAppBuilder.FileSystem.Path.GetTempPath());

        string libraryFoldersFileContent = """
                                          "libraryfolders"
                                          {
                                          	"0"
                                          	{
                                          		"path"		"C:\\Program Files (x86)\\Steam"
                                          	}
                                          }
                                          """;
        TestAppBuilder.FileSystem.Directory.CreateDirectory(@"C:\Program Files (x86)\Steam\steamapps");
        TestAppBuilder.FileSystem.File.WriteAllText(@"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf", libraryFoldersFileContent);
        
        string appmanifestFileContent = """
                                        "AppState"
                                        {
                                        	"installdir"		"Kerbal Space Program 2"
                                        }
                                        """;
        TestAppBuilder.FileSystem.File.WriteAllText(@"C:\Program Files (x86)\Steam\steamapps\appmanifest_954850.acf", appmanifestFileContent);

        using Stream? embeddedResourceStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Ksp2Redux.Tools.Launcher.Tests.MockGame.MockGame.exe");
        
        if(embeddedResourceStream == null)
            Assert.Fail("Embedded resource not found");
        
        using StreamReader reader  = new(embeddedResourceStream!);
        
        TestAppBuilder.FileSystem.Directory.CreateDirectory(@"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2");
        TestAppBuilder.FileSystem.File.WriteAllText(
            @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2\KSP2_x64.exe",
            reader.ReadToEnd());
        
        var gameExeModule = TestHelpers.GenerateMockVersionID(
            ("VERSION_TEXT", "0.2.2.0.32914"),
            ("DEBUG_INFO", "BUILD_INFO")
        );

        TestAppBuilder.ModuleDefinitionService
            .Setup(m => m.ReadModule(
                @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2\KSP2_x64_Data\Managed\Assembly-CSharp.dll"))
            .Returns(gameExeModule.module);
        
        TestAppBuilder.FileSystem.Directory.CreateDirectory(@"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2\KSP2_x64_Data\Plugins");
        TestAppBuilder.FileSystem.File.WriteAllText(@"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2\KSP2_x64_Data\Plugins\Steamworks.NET.txt", 
            "");
    }

    internal static System.Diagnostics.Process StartShortLivedPlayer(int exitCode)
    {
        var start = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/d", "/c", "exit", exitCode.ToString()])
            : new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", $"exit {exitCode}"]);
        start.CreateNoWindow = true;
        return System.Diagnostics.Process.Start(start)!;
    }

    public static void MockMessageBoxAcceptAll()
    {
        TestAppBuilder.MessageBoxService.Setup(m => m.ShowMessageBoxAsOwnedAsync(
                It.IsAny<string>(), It.IsAny<string>(), 
                It.Is<ButtonEnum>(b => b == ButtonEnum.Ok || b == ButtonEnum.OkAbort || b == ButtonEnum.OkCancel),
                It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()
            ))
            .ReturnsAsync(ButtonResult.Ok);
        TestAppBuilder.MessageBoxService.Setup(m => m.ShowMessageBoxAsOwnedAsync(
                It.IsAny<string>(), It.IsAny<string>(), 
                It.Is<ButtonEnum>(b => b == ButtonEnum.YesNo || b == ButtonEnum.YesNoAbort || b == ButtonEnum.YesNoCancel),
                It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()
            ))
            .ReturnsAsync(ButtonResult.Yes);
    }

    public static byte[] GetDiff(string oldContent, string newContent)
        => GetDiff(Encoding.ASCII.GetBytes(oldContent), Encoding.ASCII.GetBytes(newContent));
    public static byte[] GetDiff(byte[] oldContent, string newContent)
        => GetDiff(oldContent, Encoding.ASCII.GetBytes(newContent));
    public static byte[] GetDiff(byte[] oldContent, byte[] newContent)
    {
        MemoryStream output = new();
        BsDiff.BinaryPatch.Create(oldContent, newContent, output);
        return output.ToArray();
    }

    public static string DescribeFoldersAndFiles(string root)
    {
        return $"\t- {string.Join("\n\t- ",
            TestAppBuilder.FileSystem.Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))}";
    }
}
