using System.IO;
using System.Reflection;
using System.Xml.Linq;
using LedgerDesk.Application;
using LedgerDesk.Calculations;
using LedgerDesk.DataAccess;
using LedgerDesk.Desktop;
using LedgerDesk.Domain;
using LedgerDesk.Persistence;
using LedgerDesk.Reporting;
using Xunit;

namespace LedgerDesk.Desktop.Tests.Architecture;

/// <summary>
/// Automated enforcement of mandatory LedgerDesk architecture boundaries (ARCH-TEST-01 through ARCH-TEST-06)
/// and MSBuild project reference DAG acyclicity.
/// </summary>
public sealed class ArchitectureBoundaryTests
{
    private static readonly Assembly DomainAssembly = typeof(DomainAssemblyMarker).Assembly;
    private static readonly Assembly CalculationsAssembly = typeof(CalculationsAssemblyMarker).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly PersistenceAssembly = typeof(PersistenceAssemblyMarker).Assembly;
    private static readonly Assembly DataAccessAssembly = typeof(DataAccessAssemblyMarker).Assembly;
    private static readonly Assembly ReportingAssembly = typeof(ReportingAssemblyMarker).Assembly;
    private static readonly Assembly DesktopAssembly = typeof(App).Assembly;

    [Fact]
    public void ARCH_TEST_01_Domain_HasZeroInfrastructureOrOuterLayerReferences()
    {
        string[] forbidden =
        [
            "LedgerDesk.Calculations",
            "LedgerDesk.Application",
            "LedgerDesk.Persistence",
            "LedgerDesk.DataAccess",
            "LedgerDesk.Reporting",
            "LedgerDesk.Desktop",
            "Microsoft.Data.Sqlite",
            "Dapper",
            "QuestPDF",
            "ClosedXML",
            "Serilog",
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase"
        ];

        AssertNoAssemblyReferences(DomainAssembly, forbidden, "ARCH-TEST-01");
    }

    [Fact]
    public void ARCH_TEST_02_Calculations_ReferencesOnlyDomainAndBcl()
    {
        string[] referenced = CalculationsAssembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        string[] disallowed = referenced
            .Where(static name =>
                !string.Equals(name, "LedgerDesk.Domain", StringComparison.Ordinal)
                && !name.StartsWith("System", StringComparison.Ordinal)
                && !string.Equals(name, "netstandard", StringComparison.Ordinal)
                && !string.Equals(name, "mscorlib", StringComparison.Ordinal))
            .ToArray();

        Assert.True(
            disallowed.Length == 0,
            $"ARCH-TEST-02 violation: LedgerDesk.Calculations has unauthorized references: {string.Join(", ", disallowed)}");
    }

    [Fact]
    public void ARCH_TEST_03_Application_HasZeroPersistenceDataAccessReportingOrUiReferences()
    {
        string[] forbidden =
        [
            "LedgerDesk.Persistence",
            "LedgerDesk.DataAccess",
            "LedgerDesk.Reporting",
            "LedgerDesk.Desktop",
            "Microsoft.Data.Sqlite",
            "Dapper",
            "QuestPDF",
            "ClosedXML",
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase"
        ];

        AssertNoAssemblyReferences(ApplicationAssembly, forbidden, "ARCH-TEST-03");
    }

    [Fact]
    public void ARCH_TEST_04_ViewsAndViewModels_NeverReferencePersistenceDataAccessSqliteOrDapper()
    {
        string[] forbiddenNamespaces =
        [
            "LedgerDesk.Persistence",
            "LedgerDesk.DataAccess",
            "Microsoft.Data.Sqlite",
            "Dapper"
        ];

        Type[] uiTypes = DesktopAssembly
            .GetTypes()
            .Where(static t =>
                t.Namespace is not null
                && (t.Namespace.StartsWith("LedgerDesk.Desktop.ViewModels", StringComparison.Ordinal)
                    || t.Namespace.StartsWith("LedgerDesk.Desktop.Views", StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(uiTypes);

        List<string> violations = [];
        foreach (Type type in uiTypes)
        {
            InspectTypeForForbiddenDependencies(type, forbiddenNamespaces, violations);
        }

        Assert.True(
            violations.Count == 0,
            $"ARCH-TEST-04 violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ARCH_TEST_05_DomainAndCalculations_NeverUseFloatOrDouble()
    {
        List<string> violations = [];

        foreach (Assembly assembly in new[] { DomainAssembly, CalculationsAssembly })
        {
            foreach (Type type in assembly.GetTypes())
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

                foreach (FieldInfo field in type.GetFields(flags))
                {
                    if (ContainsFloatingPointType(field.FieldType))
                    {
                        violations.Add($"{type.FullName}.{field.Name} (Field: {field.FieldType.FullName})");
                    }
                }

                foreach (PropertyInfo property in type.GetProperties(flags))
                {
                    if (ContainsFloatingPointType(property.PropertyType))
                    {
                        violations.Add($"{type.FullName}.{property.Name} (Property: {property.PropertyType.FullName})");
                    }
                }

                foreach (MethodInfo method in type.GetMethods(flags))
                {
                    if (ContainsFloatingPointType(method.ReturnType))
                    {
                        violations.Add($"{type.FullName}.{method.Name}() return ({method.ReturnType.FullName})");
                    }

                    foreach (ParameterInfo parameter in method.GetParameters())
                    {
                        if (ContainsFloatingPointType(parameter.ParameterType))
                        {
                            violations.Add($"{type.FullName}.{method.Name}({parameter.Name}: {parameter.ParameterType.FullName})");
                        }
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"ARCH-TEST-05 violation(s): floating-point type found:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ARCH_TEST_06_Reporting_HasZeroDataAccessPersistenceDesktopDapperOrSqliteReferences()
    {
        string[] forbidden =
        [
            "LedgerDesk.DataAccess",
            "LedgerDesk.Persistence",
            "LedgerDesk.Desktop",
            "Dapper",
            "Microsoft.Data.Sqlite"
        ];

        AssertNoAssemblyReferences(ReportingAssembly, forbidden, "ARCH-TEST-06");
    }

    [Fact]
    public void ProjectReferenceGraph_IsStrictlyAcyclicAndMatchesAuthoritativeMatrix()
    {
        // Keep Persistence & DataAccess loaded to verify all 7 assemblies exist
        Assert.NotNull(PersistenceAssembly);
        Assert.NotNull(DataAccessAssembly);

        string repoRoot = LocateRepositoryRoot();
        string srcRoot = Path.Combine(repoRoot, "src");

        Dictionary<string, HashSet<string>> expectedEdges = new(StringComparer.Ordinal)
        {
            ["LedgerDesk.Domain"] = [],
            ["LedgerDesk.Calculations"] = ["LedgerDesk.Domain"],
            ["LedgerDesk.Application"] = ["LedgerDesk.Domain", "LedgerDesk.Calculations"],
            ["LedgerDesk.Persistence"] = ["LedgerDesk.Domain", "LedgerDesk.Application"],
            ["LedgerDesk.DataAccess"] = ["LedgerDesk.Domain", "LedgerDesk.Application", "LedgerDesk.Persistence"],
            ["LedgerDesk.Reporting"] = ["LedgerDesk.Domain", "LedgerDesk.Calculations", "LedgerDesk.Application"],
            ["LedgerDesk.Desktop"] = ["LedgerDesk.Domain", "LedgerDesk.Application", "LedgerDesk.Persistence", "LedgerDesk.DataAccess", "LedgerDesk.Reporting"]
        };

        Dictionary<string, HashSet<string>> actualEdges = new(StringComparer.Ordinal);
        foreach (string projectName in expectedEdges.Keys)
        {
            string csprojPath = Path.Combine(srcRoot, projectName, $"{projectName}.csproj");
            Assert.True(File.Exists(csprojPath), $"Expected project file missing: {csprojPath}");

            XDocument doc = XDocument.Load(csprojPath);
            HashSet<string> refs = doc
                .Descendants("ProjectReference")
                .Select(static e => Path.GetFileNameWithoutExtension(e.Attribute("Include")?.Value ?? string.Empty))
                .Where(static name => !string.IsNullOrEmpty(name))
                .ToHashSet(StringComparer.Ordinal);

            actualEdges[projectName] = refs;
            Assert.True(
                expectedEdges[projectName].SetEquals(refs),
                $"Project references mismatch for {projectName}. Expected [{string.Join(", ", expectedEdges[projectName])}], Actual [{string.Join(", ", refs)}].");
        }

        // Kahn's topological sort proves the graph is strictly acyclic
        Dictionary<string, int> inDegree = actualEdges.Keys.ToDictionary(static k => k, static _ => 0, StringComparer.Ordinal);
        foreach ((string node, HashSet<string> dependencies) in actualEdges)
        {
            inDegree[node] = dependencies.Count;
        }

        Queue<string> queue = new(inDegree.Where(static kv => kv.Value == 0).Select(static kv => kv.Key));
        int visited = 0;
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            visited++;

            foreach ((string candidate, HashSet<string> deps) in actualEdges)
            {
                if (deps.Contains(current))
                {
                    inDegree[candidate]--;
                    if (inDegree[candidate] == 0)
                    {
                        queue.Enqueue(candidate);
                    }
                }
            }
        }

        Assert.Equal(actualEdges.Count, visited);
    }

    private static void AssertNoAssemblyReferences(Assembly assembly, string[] forbiddenPrefixes, string testId)
    {
        string[] referencedNames = assembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        string[] violations = referencedNames
            .Where(name => forbiddenPrefixes.Any(prefix =>
                string.Equals(name, prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.True(
            violations.Length == 0,
            $"{testId} violation: {assembly.GetName().Name} references forbidden assembly/assemblies: {string.Join(", ", violations)}");
    }

    private static void InspectTypeForForbiddenDependencies(Type type, string[] forbiddenNamespaces, List<string> violations)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        CheckTypeRef(type.BaseType, $"{type.FullName} (BaseType)", forbiddenNamespaces, violations);
        foreach (Type iface in type.GetInterfaces())
        {
            CheckTypeRef(iface, $"{type.FullName} (Interface)", forbiddenNamespaces, violations);
        }

        foreach (FieldInfo field in type.GetFields(flags))
        {
            CheckTypeRef(field.FieldType, $"{type.FullName}.{field.Name} (Field)", forbiddenNamespaces, violations);
        }

        foreach (PropertyInfo prop in type.GetProperties(flags))
        {
            CheckTypeRef(prop.PropertyType, $"{type.FullName}.{prop.Name} (Property)", forbiddenNamespaces, violations);
        }

        foreach (ConstructorInfo ctor in type.GetConstructors(flags))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                CheckTypeRef(param.ParameterType, $"{type.FullName}.ctor({param.Name})", forbiddenNamespaces, violations);
            }

            InspectMethodLocals(ctor, $"{type.FullName}.ctor", forbiddenNamespaces, violations);
        }

        foreach (MethodInfo method in type.GetMethods(flags))
        {
            CheckTypeRef(method.ReturnType, $"{type.FullName}.{method.Name}() return", forbiddenNamespaces, violations);
            foreach (ParameterInfo param in method.GetParameters())
            {
                CheckTypeRef(param.ParameterType, $"{type.FullName}.{method.Name}({param.Name})", forbiddenNamespaces, violations);
            }

            InspectMethodLocals(method, $"{type.FullName}.{method.Name}", forbiddenNamespaces, violations);
        }

        foreach (Type nested in type.GetNestedTypes(flags))
        {
            InspectTypeForForbiddenDependencies(nested, forbiddenNamespaces, violations);
        }
    }

    private static void InspectMethodLocals(MethodBase method, string location, string[] forbiddenNamespaces, List<string> violations)
    {
        MethodBody? body = method.GetMethodBody();
        if (body is null)
        {
            return;
        }

        foreach (LocalVariableInfo local in body.LocalVariables)
        {
            CheckTypeRef(local.LocalType, $"{location} [local #{local.LocalIndex}]", forbiddenNamespaces, violations);
        }
    }

    private static void CheckTypeRef(Type? candidate, string location, string[] forbiddenNamespaces, List<string> violations)
    {
        if (candidate is null)
        {
            return;
        }

        string? ns = candidate.Namespace;
        string asmName = candidate.Assembly.GetName().Name ?? string.Empty;

        if (forbiddenNamespaces.Any(prefix =>
                (ns is not null && (string.Equals(ns, prefix, StringComparison.Ordinal) || ns.StartsWith(prefix + ".", StringComparison.Ordinal)))
                || string.Equals(asmName, prefix, StringComparison.Ordinal)
                || asmName.StartsWith(prefix + ".", StringComparison.Ordinal)))
        {
            violations.Add($"{location} references forbidden type {candidate.FullName} ({asmName})");
        }

        if (candidate.IsGenericType)
        {
            foreach (Type arg in candidate.GetGenericArguments())
            {
                CheckTypeRef(arg, $"{location}<{arg.Name}>", forbiddenNamespaces, violations);
            }
        }

        if (candidate.HasElementType)
        {
            CheckTypeRef(candidate.GetElementType(), location, forbiddenNamespaces, violations);
        }
    }

    private static bool ContainsFloatingPointType(Type type)
    {
        if (type == typeof(float) || type == typeof(double))
        {
            return true;
        }

        if (type.IsGenericType && type.GetGenericArguments().Any(ContainsFloatingPointType))
        {
            return true;
        }

        return type.HasElementType && type.GetElementType() is Type element && ContainsFloatingPointType(element);
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LedgerDesk.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate LedgerDesk.sln from test base directory.");
    }
}

