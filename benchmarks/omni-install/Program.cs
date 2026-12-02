using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;

// The driver gives both revisions the same published recipe, literal pack and stock bundle.
if (args is ["prepare"])
{
    using var original = File.OpenRead("original.bundle");
    using var stock = File.Create("stock.bundle");
    BundleRecipe.Canonicalize(original, stock);
    stock.Position = 0;
    var descriptor = BundleRecipe.DescribeSource(stock, BundleRecipeSourceKind.UnityFsData);
    using var target = File.OpenRead("modified.bundle");
    using var literals = File.Create("literals.bin");
    using var expected = File.Create("expected.bundle");
    var recipe = BundleRecipe.Generate([descriptor], [stock], target, literals, expected).Recipe;
    if (literals.Length == 0 || literals.Length >= descriptor.DataLength / 4)
        throw new InvalidDataException("Fixture must reuse stock ranges and include literal patches.");
    File.WriteAllText("recipe.json", JsonSerializer.Serialize(recipe));
    return;
}

if (args is not ["measure"])
    throw new ArgumentException("Expected prepare or measure.");

var published = JsonSerializer.Deserialize<BundleRecipe>(File.ReadAllText("recipe.json"))!;
Rebuild(); // Warm the runtime and file cache in this process.
var timer = Stopwatch.StartNew();
for (int bundle = 0; bundle < 4; bundle++)
    Rebuild();
timer.Stop();

using var result = File.OpenRead("rebuilt.bundle");
Console.WriteLine(JsonSerializer.Serialize(new
{
    seconds = timer.Elapsed.TotalSeconds,
    sha256 = Convert.ToHexString(SHA256.HashData(result))
}));

void Rebuild()
{
    using var stock = File.OpenRead("stock.bundle");
    using var literals = File.OpenRead("literals.bin");
    using var output = File.Create("rebuilt.bundle");
    published.Reconstruct([stock], literals, output);
}
