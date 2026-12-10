using System.Reflection;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class ArchitectureTests
{
    private static readonly Assembly Domain = typeof(Money).Assembly;

    private static IEnumerable<Type> DomainTypes => Domain.GetTypes().Where(t => t.Namespace?.StartsWith("Platform.Domain", StringComparison.Ordinal) == true);

    [Fact]
    public void Domain_references_only_the_base_class_library()
    {
        var external = Domain.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => !(n.StartsWith("System", StringComparison.Ordinal) || n is "netstandard" or "mscorlib" or "Microsoft.Win32.Primitives"))
            .ToList();
        Assert.Empty(external);
    }

    [Fact]
    public void Domain_project_file_has_no_package_or_project_references()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Platform.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var csproj = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Platform.Domain", "Platform.Domain.csproj"));
        Assert.DoesNotContain("<PackageReference", csproj);
        Assert.DoesNotContain("<ProjectReference", csproj);
    }

    [Fact]
    public void No_floating_point_in_the_domain()
    {
        var offenders = DomainTypes
            .SelectMany(t => SignatureTypes(t).Select(used => (t, used)))
            .Where(x => x.used == typeof(double) || x.used == typeof(float))
            .Select(x => x.t.FullName)
            .Distinct()
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Aggregates_expose_no_naked_guid()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public;
        var offenders = DomainTypes
            .Where(t => t.Namespace != "Platform.Domain.SharedKernel")
            .SelectMany(t => t.GetProperties(members).Select(p => (t, p.Name, p.PropertyType))
                .Concat(t.GetMethods(members | BindingFlags.Static).Where(m => !m.IsSpecialName).Select(m => (t, m.Name, m.ReturnType))))
            .Where(x => Flatten(x.Item3).Any(used => used == typeof(Guid)))
            .Select(x => $"{x.t.Name}.{x.Name}")
            .Distinct()
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Signature_scanner_detects_nested_generic_offenders()
    {
        // Proves the reflection rules above can fail: they would flag these shapes.
        Assert.Contains(typeof(double), SignatureTypes(typeof(ScannerProbe)));
        Assert.Contains(typeof(Guid), SignatureTypes(typeof(ScannerProbe)));
    }

    private sealed class ScannerProbe
    {
        private readonly List<IReadOnlyDictionary<string, double[]>> _hidden = [];
        public IReadOnlyList<Guid?> Ids() => [];
        public int Count => _hidden.Count;
    }

    /// <summary>Allowed module dependencies (see docs/02-architecture.md). Checked on public signatures of every type.</summary>
    private static readonly Dictionary<string, string[]> AllowedDependencies = new()
    {
        ["SharedKernel"] = [],
        ["Currency"] = ["SharedKernel"],
        ["Tenancy"] = ["SharedKernel", "Currency"],
        ["Parties"] = ["SharedKernel", "Currency", "Tenancy"],
        ["Ledger"] = ["SharedKernel", "Currency", "Tenancy", "Parties"],
        ["Documents"] = ["SharedKernel"],
        ["Extraction"] = ["SharedKernel", "Documents", "Ledger"],
        ["Statements"] = ["SharedKernel", "Currency", "Tenancy", "Parties", "Ledger"],
    };

    [Fact]
    public void Modules_depend_only_on_allowed_modules()
    {
        var violations = new List<string>();
        foreach (var type in DomainTypes)
        {
            var module = ModuleOf(type);
            if (module is null) continue;
            Assert.True(AllowedDependencies.ContainsKey(module), $"Unknown module {module}");
            foreach (var used in SignatureTypes(type))
            {
                var usedModule = ModuleOf(used);
                if (usedModule is null || usedModule == module) continue;
                if (!AllowedDependencies[module].Contains(usedModule)) violations.Add($"{type.Name} ({module}) → {used.Name} ({usedModule})");
            }
        }
        Assert.Empty(violations.Distinct());
    }

    [Fact]
    public void Every_documented_invariant_has_a_test()
    {
        string[] invariants =
        [
            "C01", "C02", "C03", "C04", "C05",
            "L01", "L02", "L03", "L04", "L05", "L06", "L07", "L08", "L09",
            "X01", "X02", "X03", "X04", "X05", "X06", "X07",
        ];
        var testNames = typeof(ArchitectureTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes<FactAttribute>(inherit: true).Any())
            .Select(m => m.Name)
            .ToList();
        var missing = invariants.Where(id => !testNames.Any(n => n.StartsWith($"INV_{id}_", StringComparison.Ordinal))).ToList();
        Assert.Empty(missing);
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static string? ModuleOf(Type type)
    {
        var ns = type.Namespace;
        if (ns is null || !ns.StartsWith("Platform.Domain.", StringComparison.Ordinal)) return null;
        var rest = ns["Platform.Domain.".Length..];
        var dot = rest.IndexOf('.');
        return dot < 0 ? rest : rest[..dot];
    }

    private static IEnumerable<Type> SignatureTypes(Type type)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var types = new List<Type>();
        if (type.BaseType is not null) types.Add(type.BaseType);
        types.AddRange(type.GetInterfaces());
        types.AddRange(type.GetFields(all).Select(f => f.FieldType));
        types.AddRange(type.GetProperties(all).Select(p => p.PropertyType));
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            if (method is MethodInfo mi) types.Add(mi.ReturnType);
            types.AddRange(method.GetParameters().Select(p => p.ParameterType));
        }
        return types.SelectMany(Flatten).Distinct();
    }

    private static IEnumerable<Type> Flatten(Type type)
    {
        if (type.HasElementType) return Flatten(type.GetElementType()!);
        if (type.IsGenericType) return new[] { type.GetGenericTypeDefinition() }.Concat(type.GetGenericArguments().SelectMany(Flatten));
        return [type];
    }
}
