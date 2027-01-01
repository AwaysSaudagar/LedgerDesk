using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using LedgerDesk.Application;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Services;
using LedgerDesk.Calculations;
using LedgerDesk.DataAccess;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Desktop;
using LedgerDesk.Desktop.Composition;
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

    /// <summary>
    /// Enforces <c>DEC-P101B-07</c> Option A across ALL seven production assemblies with zero namespace filtering
    /// and an exact <see cref="Type"/>-identity allowlist.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Detection scope:</b> Scans every type returned by <see cref="Assembly.GetTypes()"/> across
    /// <c>LedgerDesk.Domain</c>, <c>LedgerDesk.Calculations</c>, <c>LedgerDesk.Application</c>,
    /// <c>LedgerDesk.Persistence</c>, <c>LedgerDesk.DataAccess</c>, <c>LedgerDesk.Reporting</c>, and
    /// <c>LedgerDesk.Desktop</c> for static metadata references to <see cref="IFinancialYearRepository"/> or
    /// <see cref="FinancialYearRepository"/> across base types, implemented interfaces, fields, properties,
    /// events, constructors (parameters and declared locals), methods (return types, parameters, generic
    /// constraints, and declared locals), type generic constraints, generic arguments, and element types.
    /// </para>
    /// <para>
    /// <b>Honest boundaries &amp; limitations:</b> This reflection guard prevents accidental compile-time /
    /// static-type dependency bypasses across the entire production codebase. Ordinary reflection metadata
    /// inspection does <b>not</b> disassemble arbitrary method-body IL opcodes (such as bare <c>ldtoken</c> or
    /// generic method call instructions without locals), nor does it prevent raw SQL (<c>SqliteCommand</c>)
    /// against <c>company.db</c>, dynamic runtime reflection or string-based DI resolution
    /// (<c>IServiceProvider.GetService(Type.GetType(...))</c>), or misuse inside an allowlisted type itself.
    /// </para>
    /// </remarks>
    [Fact]
    public void ARCH_TEST_07_AllProductionAssemblies_RestrictFinancialYearRepositoryDependenciesToExactAllowlist()
    {
        Assembly[] allProductionAssemblies =
        [
            DomainAssembly,
            CalculationsAssembly,
            ApplicationAssembly,
            PersistenceAssembly,
            DataAccessAssembly,
            ReportingAssembly,
            DesktopAssembly
        ];

        // Exact top-level Type identity allowlist (DEC-P101B-07 Option A + DEC-P101D-03 Option A).
        // Zero namespace exemptions; CompanyProvisioningService is explicitly permitted as the 5th exact type
        // solely for atomic initial financial-year seeding inside Company Tx #2.
        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IFinancialYearRepository),
            typeof(FinancialYearRepository),
            typeof(ServiceCollectionExtensions),
            typeof(FinancialYearService),
            typeof(CompanyProvisioningService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IFinancialYearRepository),
            typeof(FinancialYearRepository)
        ];

        List<string> violations = [];
        int totalTypesScanned = 0;

        foreach (Assembly assembly in allProductionAssemblies)
        {
            Type[] assemblyTypes = assembly.GetTypes();
            Assert.NotEmpty(assemblyTypes);

            foreach (Type type in assemblyTypes)
            {
                totalTypesScanned++;
                if (IsTypeAllowedToReferenceFinancialYearRepository(type, exactAllowedTopLevelTypes))
                {
                    continue;
                }

                InspectTypeForExactTargetDependencies(type, guardedTargetTypes, violations);
            }
        }

        Assert.True(totalTypesScanned > 0);
        Assert.True(
            violations.Count == 0,
            $"ARCH-TEST-07 (DEC-P101B-07 Option A) violation(s) — unauthorized production dependency on IFinancialYearRepository/FinancialYearRepository:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ARCH_TEST_07_StaticDependencyScanner_DetectsSyntheticViolationsAcrossInspectedMetadataShapes()
    {
        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IFinancialYearRepository),
            typeof(FinancialYearRepository),
            typeof(ServiceCollectionExtensions),
            typeof(FinancialYearService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IFinancialYearRepository),
            typeof(FinancialYearRepository)
        ];

        Type[] violatingSyntheticTypes =
        [
            typeof(SyntheticCtorParamViolation),
            typeof(SyntheticFieldViolation),
            typeof(SyntheticPropertyViolation),
            typeof(SyntheticMethodParamViolation),
            typeof(SyntheticReturnTypeViolation),
            typeof(SyntheticGenericWrapperViolation),
            typeof(SyntheticConcreteRepositoryViolation),
            typeof(SyntheticInterfaceViolation),
            typeof(SyntheticBaseTypeViolation),
            typeof(SyntheticEventViolation)
        ];

        foreach (Type violatingType in violatingSyntheticTypes)
        {
            Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(violatingType, exactAllowedTopLevelTypes));
            List<string> violations = [];
            InspectTypeForExactTargetDependencies(violatingType, guardedTargetTypes, violations);
            Assert.NotEmpty(violations);
        }

        // Verify a clean synthetic type passes with zero violations.
        List<string> cleanViolations = [];
        InspectTypeForExactTargetDependencies(typeof(SyntheticCleanType), guardedTargetTypes, cleanViolations);
        Assert.Empty(cleanViolations);

        // Verify compiler-generated nested types are allowed ONLY when outermost declaring type is allowlisted.
        Type? fyServiceCompilerNested = typeof(FinancialYearService)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(static t => t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false));
        Assert.NotNull(fyServiceCompilerNested);
        Assert.True(IsTypeAllowedToReferenceFinancialYearRepository(fyServiceCompilerNested, exactAllowedTopLevelTypes));

        // Non-compiler-generated nested type inside a non-allowlisted type is NOT exempt.
        Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(typeof(SyntheticNonAllowedNested), exactAllowedTopLevelTypes));
    }

    /// <summary>
    /// Enforces <c>DEC-P10-06</c> Option A across ALL seven production assemblies with zero namespace filtering
    /// and an exact <see cref="Type"/>-identity allowlist for <see cref="IDocumentSeriesRepository"/> and
    /// <see cref="DocumentSeriesRepository"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Detection scope:</b> Scans every type returned by <see cref="Assembly.GetTypes()"/> across
    /// <c>LedgerDesk.Domain</c>, <c>LedgerDesk.Calculations</c>, <c>LedgerDesk.Application</c>,
    /// <c>LedgerDesk.Persistence</c>, <c>LedgerDesk.DataAccess</c>, <c>LedgerDesk.Reporting</c>, and
    /// <c>LedgerDesk.Desktop</c> for static metadata references to <see cref="IDocumentSeriesRepository"/> or
    /// <see cref="DocumentSeriesRepository"/> across base types, implemented interfaces, fields, properties,
    /// events, constructors (parameters and declared locals), methods (return types, parameters, generic
    /// constraints, and declared locals), type generic constraints, generic arguments, and element types.
    /// </para>
    /// <para>
    /// <b>Honest boundaries &amp; limitations:</b> This reflection guard prevents accidental compile-time /
    /// static-type dependency bypasses across the entire production codebase. Ordinary reflection metadata
    /// inspection does <b>not</b> disassemble arbitrary method-body IL opcodes (such as bare <c>ldtoken</c> or
    /// generic method call instructions without locals), nor does it prevent raw SQL (<c>SqliteCommand</c>)
    /// against <c>company.db</c>, dynamic runtime reflection or string-based DI resolution
    /// (<c>IServiceProvider.GetService(Type.GetType(...))</c>), or misuse inside an allowlisted type itself.
    /// </para>
    /// </remarks>
    [Fact]
    public void ARCH_TEST_08_AllProductionAssemblies_RestrictDocumentSeriesRepositoryDependenciesToExactAllowlist()
    {
        Assembly[] allProductionAssemblies =
        [
            DomainAssembly,
            CalculationsAssembly,
            ApplicationAssembly,
            PersistenceAssembly,
            DataAccessAssembly,
            ReportingAssembly,
            DesktopAssembly
        ];

        // Exact top-level Type identity allowlist (DEC-P10-06 Option A + DEC-P101D-03 Option A).
        // Zero namespace exemptions; CompanyProvisioningService is explicitly permitted as the 5th exact type
        // solely for atomic initial document-series seeding inside Company Tx #2.
        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IDocumentSeriesRepository),
            typeof(DocumentSeriesRepository),
            typeof(ServiceCollectionExtensions),
            typeof(DocumentSeriesService),
            typeof(CompanyProvisioningService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IDocumentSeriesRepository),
            typeof(DocumentSeriesRepository)
        ];

        List<string> violations = [];
        int totalTypesScanned = 0;

        foreach (Assembly assembly in allProductionAssemblies)
        {
            Type[] assemblyTypes = assembly.GetTypes();
            Assert.NotEmpty(assemblyTypes);

            foreach (Type type in assemblyTypes)
            {
                totalTypesScanned++;
                if (IsTypeAllowedToReferenceFinancialYearRepository(type, exactAllowedTopLevelTypes))
                {
                    continue;
                }

                InspectTypeForExactTargetDependencies(type, guardedTargetTypes, violations);
            }
        }

        Assert.True(totalTypesScanned > 0);
        Assert.True(
            violations.Count == 0,
            $"ARCH-TEST-08 (DEC-P10-06 Option A) violation(s) — unauthorized production dependency on IDocumentSeriesRepository/DocumentSeriesRepository:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ARCH_TEST_08_StaticDependencyScanner_DetectsSyntheticDocumentSeriesViolationsAcrossInspectedMetadataShapes()
    {
        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IDocumentSeriesRepository),
            typeof(DocumentSeriesRepository),
            typeof(ServiceCollectionExtensions),
            typeof(DocumentSeriesService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IDocumentSeriesRepository),
            typeof(DocumentSeriesRepository)
        ];

        Type[] violatingSyntheticTypes =
        [
            typeof(SyntheticDocSeriesCtorParamViolation),
            typeof(SyntheticDocSeriesFieldViolation),
            typeof(SyntheticDocSeriesPropertyViolation),
            typeof(SyntheticDocSeriesMethodParamViolation),
            typeof(SyntheticDocSeriesReturnTypeViolation),
            typeof(SyntheticDocSeriesGenericWrapperViolation),
            typeof(SyntheticDocSeriesConcreteRepositoryViolation),
            typeof(SyntheticDocSeriesBaseTypeViolation),
            typeof(SyntheticDocSeriesEventViolation)
        ];

        foreach (Type violatingType in violatingSyntheticTypes)
        {
            Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(violatingType, exactAllowedTopLevelTypes));
            List<string> violations = [];
            InspectTypeForExactTargetDependencies(violatingType, guardedTargetTypes, violations);
            Assert.NotEmpty(violations);
        }

        List<string> cleanViolations = [];
        InspectTypeForExactTargetDependencies(typeof(SyntheticCleanType), guardedTargetTypes, cleanViolations);
        Assert.Empty(cleanViolations);

        // Compiler-generated nested types of DocumentSeriesService are allowed strictly because
        // their outermost declaring type is in the exact 4-type allowlist.
        Type? dsServiceCompilerNested = typeof(DocumentSeriesService)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(static t => t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false));
        Assert.NotNull(dsServiceCompilerNested);
        Assert.True(IsTypeAllowedToReferenceFinancialYearRepository(dsServiceCompilerNested, exactAllowedTopLevelTypes));

        Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(typeof(SyntheticNonAllowedNested), exactAllowedTopLevelTypes));
    }

    /// <summary>
    /// Enforces <c>DEC-P10-02</c> Option A and <c>DEC-P10-07.4</c> Option A across ALL seven production
    /// assemblies with zero namespace filtering:
    /// (1) restricts dependencies on internal <see cref="ICompanyProvisioningRegistryStore"/> and
    /// <see cref="CompanyProvisioningRegistryStore"/> strictly to the exact 4-type allowlist;
    /// (2) verifies <see cref="FailClosedOperatorRecoveryAuthorizationPolicy"/> is the SOLE concrete
    /// production implementation of <see cref="IOperatorRecoveryAuthorizationPolicy"/>;
    /// (3) verifies public <see cref="ICompanyRegistryRepository"/> exposes zero provisioning-transition methods;
    /// (4) verifies <see cref="ICompanyProvisioningService"/> exposes zero post-provisioning FY/document-series
    /// mutation methods (<c>DEC-P101D-03</c> Option A) and zero Deactivate/Reactivate methods (<c>DEC-P101D-06</c> Option B).
    /// </summary>
    [Fact]
    public void ARCH_TEST_09_AllProductionAssemblies_RestrictProvisioningStoreAndEnforceFailClosedP3PolicyExclusivity()
    {
        Assembly[] allProductionAssemblies =
        [
            DomainAssembly,
            CalculationsAssembly,
            ApplicationAssembly,
            PersistenceAssembly,
            DataAccessAssembly,
            ReportingAssembly,
            DesktopAssembly
        ];

        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(ICompanyProvisioningRegistryStore),
            typeof(CompanyProvisioningRegistryStore),
            typeof(ServiceCollectionExtensions),
            typeof(CompanyProvisioningService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(ICompanyProvisioningRegistryStore),
            typeof(CompanyProvisioningRegistryStore)
        ];

        List<string> storeViolations = [];
        List<Type> recoveryPolicyImplementations = [];

        foreach (Assembly assembly in allProductionAssemblies)
        {
            foreach (Type type in assembly.GetTypes())
            {
                if (!type.IsInterface && !type.IsAbstract
                    && typeof(IOperatorRecoveryAuthorizationPolicy).IsAssignableFrom(type))
                {
                    recoveryPolicyImplementations.Add(type);
                }

                if (IsTypeAllowedToReferenceFinancialYearRepository(type, exactAllowedTopLevelTypes))
                {
                    continue;
                }

                InspectTypeForExactTargetDependencies(type, guardedTargetTypes, storeViolations);
            }
        }

        Assert.True(
            storeViolations.Count == 0,
            $"ARCH-TEST-09 (DEC-P10-02 Option A) violation(s) — unauthorized production dependency on ICompanyProvisioningRegistryStore/CompanyProvisioningRegistryStore:{Environment.NewLine}{string.Join(Environment.NewLine, storeViolations)}");

        // DEC-P10-07.4 Option A: FailClosedOperatorRecoveryAuthorizationPolicy must be the SOLE production implementation.
        Type solePolicy = Assert.Single(recoveryPolicyImplementations);
        Assert.Equal(typeof(FailClosedOperatorRecoveryAuthorizationPolicy), solePolicy);

        // Public ICompanyRegistryRepository must never expose provisioning transitions or SetActiveAsync.
        string[] publicRegistryMethods = typeof(ICompanyRegistryRepository)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(static m => m.Name)
            .ToArray();
        Assert.DoesNotContain(publicRegistryMethods, static name => name.Contains("Provisioning", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(publicRegistryMethods, static name => name.Contains("MarkReady", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(publicRegistryMethods, static name => name.Contains("SetActive", StringComparison.OrdinalIgnoreCase));

        // ICompanyProvisioningService must never expose post-provisioning FY/series mutations or Deactivate/Reactivate.
        string[] publicProvisioningMethods = typeof(ICompanyProvisioningService)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(static m => m.Name)
            .ToArray();
        Assert.DoesNotContain(publicProvisioningMethods, static name => name.Contains("FinancialYear", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(publicProvisioningMethods, static name => name.Contains("DocumentSeries", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(publicProvisioningMethods, static name => name.Contains("Deactivate", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(publicProvisioningMethods, static name => name.Contains("Reactivate", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Enforces <c>P10.2</c> (<c>ACCT-FIFO-SPEC-7.5.2 §2.1 Rule 1</c>) across ALL seven production assemblies
    /// with zero namespace filtering and an exact <see cref="Type"/>-identity allowlist restricting direct
    /// dependencies on <see cref="IJournalEntryRepository"/> and <see cref="JournalEntryRepository"/> strictly
    /// to <c>[IJournalEntryRepository, JournalEntryRepository, ServiceCollectionExtensions, JournalPostingService]</c>.
    /// </summary>
    [Fact]
    public void ARCH_TEST_10_AllProductionAssemblies_RestrictJournalEntryRepositoryDependenciesToExactAllowlist()
    {
        Assembly[] allProductionAssemblies =
        [
            DomainAssembly,
            CalculationsAssembly,
            ApplicationAssembly,
            PersistenceAssembly,
            DataAccessAssembly,
            ReportingAssembly,
            DesktopAssembly
        ];

        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IJournalEntryRepository),
            typeof(JournalEntryRepository),
            typeof(ServiceCollectionExtensions),
            typeof(JournalPostingService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IJournalEntryRepository),
            typeof(JournalEntryRepository)
        ];

        List<string> violations = [];
        int totalTypesScanned = 0;

        foreach (Assembly assembly in allProductionAssemblies)
        {
            Type[] assemblyTypes = assembly.GetTypes();
            Assert.NotEmpty(assemblyTypes);

            foreach (Type type in assemblyTypes)
            {
                totalTypesScanned++;
                if (IsTypeAllowedToReferenceFinancialYearRepository(type, exactAllowedTopLevelTypes))
                {
                    continue;
                }

                InspectTypeForExactTargetDependencies(type, guardedTargetTypes, violations);
            }
        }

        Assert.True(totalTypesScanned > 0);
        Assert.True(
            violations.Count == 0,
            $"ARCH-TEST-10 (P10.2) violation(s) — unauthorized production dependency on IJournalEntryRepository/JournalEntryRepository:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ARCH_TEST_10_StaticDependencyScanner_DetectsSyntheticJournalEntryViolationsAcrossInspectedMetadataShapes()
    {
        HashSet<Type> exactAllowedTopLevelTypes =
        [
            typeof(IJournalEntryRepository),
            typeof(JournalEntryRepository),
            typeof(ServiceCollectionExtensions),
            typeof(JournalPostingService)
        ];

        HashSet<Type> guardedTargetTypes =
        [
            typeof(IJournalEntryRepository),
            typeof(JournalEntryRepository)
        ];

        Type[] violatingSyntheticTypes =
        [
            typeof(SyntheticJournalCtorParamViolation),
            typeof(SyntheticJournalFieldViolation),
            typeof(SyntheticJournalPropertyViolation),
            typeof(SyntheticJournalMethodParamViolation),
            typeof(SyntheticJournalReturnTypeViolation),
            typeof(SyntheticJournalGenericWrapperViolation),
            typeof(SyntheticJournalConcreteRepositoryViolation),
            typeof(SyntheticJournalBaseTypeViolation),
            typeof(SyntheticJournalEventViolation)
        ];

        foreach (Type violatingType in violatingSyntheticTypes)
        {
            Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(violatingType, exactAllowedTopLevelTypes));
            List<string> violations = [];
            InspectTypeForExactTargetDependencies(violatingType, guardedTargetTypes, violations);
            Assert.NotEmpty(violations);
        }

        List<string> cleanViolations = [];
        InspectTypeForExactTargetDependencies(typeof(SyntheticCleanType), guardedTargetTypes, cleanViolations);
        Assert.Empty(cleanViolations);

        Type? jrnServiceCompilerNested = typeof(JournalPostingService)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(static t => t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false));
        Assert.NotNull(jrnServiceCompilerNested);
        Assert.True(IsTypeAllowedToReferenceFinancialYearRepository(jrnServiceCompilerNested, exactAllowedTopLevelTypes));

        Assert.False(IsTypeAllowedToReferenceFinancialYearRepository(typeof(SyntheticNonAllowedNested), exactAllowedTopLevelTypes));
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

    private static bool IsTypeAllowedToReferenceFinancialYearRepository(
        Type candidate,
        HashSet<Type> exactAllowedTopLevelTypes)
    {
        if (exactAllowedTopLevelTypes.Contains(candidate))
        {
            return true;
        }

        if (!candidate.IsNested || !candidate.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
        {
            return false;
        }

        // Walk declaring types strictly: compiler-generated nested types (e.g., async state machines
        // or lambda display classes) are permitted ONLY if their outermost declaring type is in the
        // exact allowlist and every intermediate declaring type is either compiler-generated or allowlisted.
        Type? current = candidate.DeclaringType;
        while (current is not null)
        {
            if (current.DeclaringType is null)
            {
                return exactAllowedTopLevelTypes.Contains(current);
            }

            if (!exactAllowedTopLevelTypes.Contains(current)
                && !current.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                return false;
            }

            current = current.DeclaringType;
        }

        return false;
    }

    private static void InspectTypeForExactTargetDependencies(
        Type type,
        HashSet<Type> targetTypes,
        List<string> violations)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        CheckExactTargetTypeRef(type.BaseType, $"{type.FullName} (BaseType)", targetTypes, violations);
        foreach (Type iface in type.GetInterfaces())
        {
            CheckExactTargetTypeRef(iface, $"{type.FullName} (Interface)", targetTypes, violations);
        }

        foreach (Type genericParam in type.GetGenericArguments())
        {
            foreach (Type constraint in genericParam.GetGenericParameterConstraints())
            {
                CheckExactTargetTypeRef(constraint, $"{type.FullName}<{genericParam.Name}> (GenericConstraint)", targetTypes, violations);
            }
        }

        foreach (FieldInfo field in type.GetFields(flags))
        {
            CheckExactTargetTypeRef(field.FieldType, $"{type.FullName}.{field.Name} (Field)", targetTypes, violations);
        }

        foreach (PropertyInfo prop in type.GetProperties(flags))
        {
            CheckExactTargetTypeRef(prop.PropertyType, $"{type.FullName}.{prop.Name} (Property)", targetTypes, violations);
        }

        foreach (EventInfo evt in type.GetEvents(flags))
        {
            CheckExactTargetTypeRef(evt.EventHandlerType, $"{type.FullName}.{evt.Name} (Event)", targetTypes, violations);
        }

        foreach (ConstructorInfo ctor in type.GetConstructors(flags))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                CheckExactTargetTypeRef(param.ParameterType, $"{type.FullName}.ctor({param.Name})", targetTypes, violations);
            }

            InspectMethodLocalsForExactTargets(ctor, $"{type.FullName}.ctor", targetTypes, violations);
        }

        foreach (MethodInfo method in type.GetMethods(flags))
        {
            CheckExactTargetTypeRef(method.ReturnType, $"{type.FullName}.{method.Name}() return", targetTypes, violations);
            foreach (ParameterInfo param in method.GetParameters())
            {
                CheckExactTargetTypeRef(param.ParameterType, $"{type.FullName}.{method.Name}({param.Name})", targetTypes, violations);
            }

            if (method.IsGenericMethodDefinition)
            {
                foreach (Type genericParam in method.GetGenericArguments())
                {
                    foreach (Type constraint in genericParam.GetGenericParameterConstraints())
                    {
                        CheckExactTargetTypeRef(
                            constraint,
                            $"{type.FullName}.{method.Name}<{genericParam.Name}> (GenericConstraint)",
                            targetTypes,
                            violations);
                    }
                }
            }

            InspectMethodLocalsForExactTargets(method, $"{type.FullName}.{method.Name}", targetTypes, violations);
        }
    }

    private static void InspectMethodLocalsForExactTargets(
        MethodBase method,
        string location,
        HashSet<Type> targetTypes,
        List<string> violations)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (body is null)
        {
            return;
        }

        foreach (LocalVariableInfo local in body.LocalVariables)
        {
            CheckExactTargetTypeRef(local.LocalType, $"{location} [local #{local.LocalIndex}]", targetTypes, violations);
        }
    }

    private static void CheckExactTargetTypeRef(
        Type? candidate,
        string location,
        HashSet<Type> targetTypes,
        List<string> violations)
    {
        if (candidate is null)
        {
            return;
        }

        if (targetTypes.Contains(candidate))
        {
            violations.Add($"{location} references restricted type {candidate.FullName}");
        }

        if (candidate.IsGenericType)
        {
            Type definition = candidate.GetGenericTypeDefinition();
            if (targetTypes.Contains(definition))
            {
                violations.Add($"{location} references restricted generic definition {definition.FullName}");
            }

            foreach (Type arg in candidate.GetGenericArguments())
            {
                CheckExactTargetTypeRef(arg, $"{location}<{arg.Name}>", targetTypes, violations);
            }
        }

        if (candidate.HasElementType)
        {
            CheckExactTargetTypeRef(candidate.GetElementType(), location, targetTypes, violations);
        }
    }

    private sealed class SyntheticCtorParamViolation(IFinancialYearRepository repo)
    {
        public int Touch() => repo.GetHashCode();
    }

    private sealed class SyntheticFieldViolation(object? raw)
    {
        private readonly IFinancialYearRepository? _repo = raw as IFinancialYearRepository;
        public bool HasRepo() => _repo is not null;
    }

    private sealed class SyntheticPropertyViolation
    {
        public IFinancialYearRepository? Repo { get; init; }
    }

    private sealed class SyntheticMethodParamViolation
    {
        public static int Inspect(IFinancialYearRepository repo) => repo.GetHashCode();
    }

    private sealed class SyntheticReturnTypeViolation
    {
        public static IFinancialYearRepository? Resolve() => null;
    }

    private sealed class SyntheticGenericWrapperViolation
    {
        public Lazy<IFinancialYearRepository>? Wrapper { get; init; }
    }

    private sealed class SyntheticConcreteRepositoryViolation(object? raw)
    {
        private readonly FinancialYearRepository? _concrete = raw as FinancialYearRepository;
        public bool HasConcrete() => _concrete is not null;
    }

    private interface ISyntheticSubInterface : IFinancialYearRepository
    {
    }

    private abstract class SyntheticInterfaceViolation : ISyntheticSubInterface
    {
        public abstract Task<long> CreateAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, FinancialYearRecord financialYear, CancellationToken cancellationToken = default);
        public abstract Task<bool> UpdateMetadataAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, long financialYearId, string label, DateOnly startDate, DateOnly endDate, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
        public abstract Task<bool> SetStatusAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, long financialYearId, LedgerDesk.Domain.Accounting.FinancialYearStatus status, DateOnly? lockDate, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
        public abstract Task<bool> SetDefaultAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, long financialYearId, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByIdAsync(string companyId, long financialYearId, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByIdAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, long financialYearId, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByLabelAsync(string companyId, string label, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByLabelAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, string label, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetDefaultAsync(string companyId, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetDefaultAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByDateAsync(string companyId, DateOnly targetDate, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearRecord?> GetByDateAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, DateOnly targetDate, CancellationToken cancellationToken = default);
        public abstract Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(string companyId, CancellationToken cancellationToken = default);
        public abstract Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(string companyId, long financialYearId, CancellationToken cancellationToken = default);
        public abstract Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(LedgerDesk.Application.Abstractions.IUnitOfWork unitOfWork, long financialYearId, CancellationToken cancellationToken = default);
    }

    private abstract class SyntheticGenericBase<T>
    {
        public T? Value { get; init; }
    }

    private sealed class SyntheticBaseTypeViolation : SyntheticGenericBase<IFinancialYearRepository>
    {
    }

    private sealed class SyntheticEventViolation
    {
        public event Action<IFinancialYearRepository>? RepositoryResolved;
        public void Raise(IFinancialYearRepository repo) => RepositoryResolved?.Invoke(repo);
    }

    private sealed class SyntheticCleanType
    {
        public string Name { get; init; } = string.Empty;
    }

    private sealed class SyntheticNonAllowedNested
    {
        public string Value { get; init; } = string.Empty;
    }

    private sealed class SyntheticDocSeriesCtorParamViolation(IDocumentSeriesRepository repo)
    {
        public int Touch() => repo.GetHashCode();
    }

    private sealed class SyntheticDocSeriesFieldViolation(object? raw)
    {
        private readonly IDocumentSeriesRepository? _repo = raw as IDocumentSeriesRepository;
        public bool HasRepo() => _repo is not null;
    }

    private sealed class SyntheticDocSeriesPropertyViolation
    {
        public IDocumentSeriesRepository? Repo { get; init; }
    }

    private sealed class SyntheticDocSeriesMethodParamViolation
    {
        public static int Inspect(IDocumentSeriesRepository repo) => repo.GetHashCode();
    }

    private sealed class SyntheticDocSeriesReturnTypeViolation
    {
        public static IDocumentSeriesRepository? Resolve() => null;
    }

    private sealed class SyntheticDocSeriesGenericWrapperViolation
    {
        public Lazy<IDocumentSeriesRepository>? Wrapper { get; init; }
    }

    private sealed class SyntheticDocSeriesConcreteRepositoryViolation(object? raw)
    {
        private readonly DocumentSeriesRepository? _concrete = raw as DocumentSeriesRepository;
        public bool HasConcrete() => _concrete is not null;
    }

    private sealed class SyntheticDocSeriesBaseTypeViolation : SyntheticGenericBase<IDocumentSeriesRepository>
    {
    }

    private sealed class SyntheticDocSeriesEventViolation
    {
        public event Action<IDocumentSeriesRepository>? RepositoryResolved;
        public void Raise(IDocumentSeriesRepository repo) => RepositoryResolved?.Invoke(repo);
    }

    private sealed class SyntheticJournalCtorParamViolation(IJournalEntryRepository repo)
    {
        public int Touch() => repo.GetHashCode();
    }

    private sealed class SyntheticJournalFieldViolation(object? raw)
    {
        private readonly IJournalEntryRepository? _repo = raw as IJournalEntryRepository;
        public bool HasRepo() => _repo is not null;
    }

    private sealed class SyntheticJournalPropertyViolation
    {
        public IJournalEntryRepository? Repo { get; init; }
    }

    private sealed class SyntheticJournalMethodParamViolation
    {
        public static int Inspect(IJournalEntryRepository repo) => repo.GetHashCode();
    }

    private sealed class SyntheticJournalReturnTypeViolation
    {
        public static IJournalEntryRepository? Resolve() => null;
    }

    private sealed class SyntheticJournalGenericWrapperViolation
    {
        public Lazy<IJournalEntryRepository>? Wrapper { get; init; }
    }

    private sealed class SyntheticJournalConcreteRepositoryViolation(object? raw)
    {
        private readonly JournalEntryRepository? _concrete = raw as JournalEntryRepository;
        public bool HasConcrete() => _concrete is not null;
    }

    private sealed class SyntheticJournalBaseTypeViolation : SyntheticGenericBase<IJournalEntryRepository>
    {
    }

    private sealed class SyntheticJournalEventViolation
    {
        public event Action<IJournalEntryRepository>? RepositoryResolved;
        public void Raise(IJournalEntryRepository repo) => RepositoryResolved?.Invoke(repo);
    }
}

