using System.IO;
using System.Text;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed class ModelDatabase
{
    private readonly List<ToolboxModel> _models = [];
    private readonly Dictionary<string, ToolboxModel> _aliases = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ToolboxModel> Models => _models;

    public ModelDatabase(PayloadPaths paths, LogService log)
    {
        if (!File.Exists(paths.ModelsFile))
        {
            log.Warn("models", "dev.csv not found: " + paths.ModelsFile);
            return;
        }

        var lines = File.ReadAllLines(paths.ModelsFile, Encoding.UTF8);
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var raw = lines[lineIndex];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var fields = raw.Split(',');
            var productField = fields[0].Trim();
            if (!productField.StartsWith('[')
                || productField.Equals("[product]", StringComparison.OrdinalIgnoreCase))
                continue;

            // The localized header row has bracketed column names in every field.
            if (fields.Length > 1 && fields[1].TrimStart().StartsWith('['))
                continue;

            if (fields.Length != 13)
            {
                log.Warn("models",
                    $"Skipping dev.csv line {lineIndex + 1}: expected 13 fields, got {fields.Length}.");
                continue;
            }

            var product = productField.Trim('[', ']');
            if (string.IsNullOrWhiteSpace(product) || product == "-") continue;

            var press = fields[8].Trim().Equals("y", StringComparison.OrdinalIgnoreCase);
            var chineseName = fields[1].Trim();
            var model = new ToolboxModel
            {
                Product = product,
                Name = chineseName,
                EnglishName = EnglishNameFor(product, chineseName),
                Cpu = CpuNameFor(fields[2].Trim()),
                StorageType = fields[3].Trim(),
                BlPlan = fields[4].Trim(),
                BlPlanFrp = fields[5].Trim(),
                ParLayout = fields[6].Trim(),
                BootPartition = string.IsNullOrWhiteSpace(fields[7]) ? "boot" : fields[7].Trim(),
                PressKeyToEdl = press,
                EdlConfigurePlan = string.IsNullOrWhiteSpace(fields[9]) ? "common" : fields[9].Trim()
            };
            _models.Add(model);
            _aliases[product] = model;
        }

        AddAliases("P855A01", "P855A02", "P855A21");
        AddAliases("P875A02", "P875A12", "P875N02", "NX666J");
        AddAliases("P725A12", "P725A02");
        AddAliases("P768A02", "P768S01");
        AddAliases("NX729J", "NX729J-UN");
        // 1.3.1 split the old PQ83A01 row into Z60 Ultra (NX721J) and RedMagic 9 (NX769J);
        // the raw PQ83A01 product code belongs to RedMagic 9.
        AddAliases("NX769J", "PQ83A01");
        AddAliases("NX711J", "PQ82A01", "NX712J");
        AddAliases("NX733J", "NX733J_NY", "NX736J");
        AddAliases("NP03J", "PQ83P01", "PQ83P02");
        AddAliases("NX741J", "PQ85A01");
        AddAliases("NP05J", "PQ84P01");
        AddAliases("NX789J", "PQ84A01");
        AddAliases("NX779J", "PQ83A06");
        AddAliases("NP02J", "K68");

        log.Info("models", $"Loaded {_models.Count} models from dev.csv");
    }

    private static readonly Dictionary<string, string> EnglishModels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["P636A01"] = "ZTE V890",
        ["P725A12"] = "ZTE Axon 11 5G / Axon 20 5G / Blade 20 Pro 5G",
        ["NX651J"] = "Nubia Play 5G",
        ["P768A02"] = "ZTE A31 5G / S30 Pro",
        ["ailsa_ii"] = "ZTE Axon 7",
        ["NX563J"] = "Nubia Z17",
        ["NX609J"] = "Nubia RedMagic",
        ["P845A02"] = "ZTE Axon 9 / Axon 9 Pro",
        ["NX606J"] = "Nubia Z18",
        ["NX616J"] = "Nubia X",
        ["NX619J"] = "Nubia RedMagic Mars",
        ["P855A01"] = "ZTE Axon 10 Pro (4G / 5G)",
        ["TP1803"] = "Nubia Mini 5G",
        ["NX629J"] = "RedMagic 3 / 3S",
        ["P855A23"] = "China Mobile Pioneer X1",
        ["P865A02"] = "ZTE Axon 10s Pro",
        ["NX659J"] = "RedMagic 5G / 5S",
        ["P870A01"] = "ZTE Axon 30 5G / Axon 30S / Axon 40 Pro / A41 5G",
        ["P875A02"] = "ZTE A31 Pro 5G / Axon 30 Pro 5G / Axon 30 Ultra / Nubia Z30 Pro / Pad 3D / RedMagic 6R",
        ["NX669J"] = "RedMagic 6 / 6 Pro / 6S Pro",
        ["NX701J"] = "ZTE Axon 40 Ultra / A41 Ultra / Nubia Z40 Pro",
        ["NX679J"] = "RedMagic 7 / 7 Pro",
        ["NP01J"] = "ZTE Axon Pad / RedMagic Gaming Tablet",
        ["NX679S"] = "RedMagic 7S",
        ["NX709S"] = "RedMagic 7S Pro",
        ["NP02J"] = "Nubia Pad 3D II / RedMagic Tablet 3D Explorer",
        ["NX729J"] = "RedMagic 8 series (China / Global)",
        ["NX711J"] = "ZTE Axon 60 Ultra / Nubia Z50 / Z50 Ultra / Z50S Pro / Z60S Pro",
        ["NX721J"] = "Nubia Z60 Ultra (standard / photographer / starry)",
        ["NX769J"] = "RedMagic 9 series",
        ["NX779J"] = "RedMagic 10 Air",
        ["NP03J"] = "Nubia Tablet Pro / RedMagic Gaming Tablet Pro",
        ["NX789J"] = "RedMagic 10 series",
        ["NX733J"] = "Nubia Z70 Ultra (standard / New Year / Starry TD)",
        ["NX737J"] = "Nubia Z70S Ultra Photographer Edition",
        ["NX799J"] = "RedMagic 11 Air",
        ["NP05J"] = "RedMagic Gaming Tablet 3 Pro",
        ["NX809J"] = "RedMagic 11 series",
        ["NX741J"] = "Nubia Z80 Ultra"
    };

    private static readonly Dictionary<string, string> EnglishCpus = new(StringComparer.OrdinalIgnoreCase)
    {
        ["骁龙660"] = "Snapdragon 660",
        ["骁龙7Gen1"] = "Snapdragon 7 Gen 1",
        ["骁龙765G"] = "Snapdragon 765G",
        ["骁龙768G"] = "Snapdragon 768G",
        ["骁龙820"] = "Snapdragon 820",
        ["骁龙835"] = "Snapdragon 835",
        ["骁龙845"] = "Snapdragon 845",
        ["骁龙855"] = "Snapdragon 855",
        ["骁龙865"] = "Snapdragon 865",
        ["骁龙870"] = "Snapdragon 870",
        ["骁龙888"] = "Snapdragon 888",
        ["骁龙8Gen1"] = "Snapdragon 8 Gen 1",
        ["骁龙8+"] = "Snapdragon 8+ Gen 1",
        ["骁龙8Gen2"] = "Snapdragon 8 Gen 2",
        ["骁龙8Gen3"] = "Snapdragon 8 Gen 3",
        ["骁龙8E"] = "Snapdragon 8 Elite",
        ["骁龙8E5"] = "Snapdragon 8 Elite Gen 5"
    };

    private static string EnglishNameFor(string product, string csvName)
    {
        if (EnglishModels.TryGetValue(product, out var english)) return english;

        // Keep the selector English-only even if a future dev.csv row has no translation yet.
        var ascii = new string(csvName.Where(c => c < 128).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(ascii) || ascii.Length < 2 ? product : ascii;
    }

    private static string CpuNameFor(string cpu)
    {
        if (EnglishCpus.TryGetValue(cpu, out var english)) return english;
        if (cpu.StartsWith("骁龙", StringComparison.Ordinal))
            return "Snapdragon " + cpu[2..].Replace("Gen", " Gen ", StringComparison.Ordinal).Trim();
        return cpu;
    }

    private void AddAliases(string product, params string[] aliases)
    {
        if (!_aliases.TryGetValue(product, out var model)) return;
        foreach (var alias in aliases) _aliases[alias] = model;
    }

    public ToolboxModel? Find(string? product)
    {
        if (string.IsNullOrWhiteSpace(product)) return null;
        return _aliases.TryGetValue(product.Trim(), out var model) ? model : null;
    }

    public ToolboxModel? FindByProductOrName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var direct = Find(text);
        if (direct is not null) return direct;
        return _models.FirstOrDefault(m =>
            m.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || m.EnglishName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || m.Name.Contains(text, StringComparison.OrdinalIgnoreCase));
    }
}
