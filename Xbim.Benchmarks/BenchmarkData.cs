using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Xbim.Common;
using Xbim.Common.Step21;
using Xbim.Ifc4.Interfaces;
using Xbim.IO;
using Xbim.IO.Esent;
using Xbim.IO.Memory;
using Xbim.IO.SQLite;

namespace Xbim.Benchmarks;

public enum Backend { Esent, Sqlite, Memory }
public enum Scenario
{
    EsentDefault, EsentInverse,
    SqliteDefault, SqliteInverse, SqliteType, SqliteEntity, SqliteGreedy, SqliteCombined,
    SqliteInverseType, SqliteInverseEntity, SqliteTypeEntity, SqliteAllCaches,
    SqliteGreedyInverse, SqliteGreedyType, SqliteGreedyEntity,
    SqliteGreedyInverseType, SqliteGreedyInverseEntity, SqliteGreedyTypeEntity,
    SqliteFlex, SqliteFlexAllCaches,
    MemoryDefault, MemoryInverse
}

public sealed class Manifest
{
    public string Source { get; set; }
    public string SourceHash { get; set; }
    public string EsentHash { get; set; }
    public string SqliteHash { get; set; }
    public XbimSchemaVersion Schema { get; set; }
    public long EntityCount { get; set; }
    public long Products { get; set; }
    public long Walls { get; set; }
    public long ActivatedProducts { get; set; }
    public long Inverses { get; set; }
}

public sealed class Dataset
{
    public const string EnvironmentVariable = "XBIM_BENCHMARK_DATA";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string DirectoryPath { get; }
    public Manifest Manifest { get; }
    public string EsentPath => Path.Combine(DirectoryPath, "model.xbim");
    public string SqlitePath => Path.Combine(DirectoryPath, "model.xbimp");

    private Dataset(string directory, Manifest manifest) { DirectoryPath = directory; Manifest = manifest; }

    public static Dataset Load(string directory, bool verifyHashes)
    {
        directory = Path.GetFullPath(directory);
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(directory, "manifest.json")), JsonOptions)
            ?? throw new InvalidDataException("Invalid benchmark manifest.");
        var data = new Dataset(directory, manifest);
        if (verifyHashes && (Hash(manifest.Source) != manifest.SourceHash || Hash(data.SqlitePath) != manifest.SqliteHash))
            throw new InvalidDataException("The source IFC or SQLite database changed since preparation. Prepare a new dataset.");
        if (!File.Exists(data.EsentPath)) throw new FileNotFoundException("Prepared ESENT database not found.", data.EsentPath);
        return data;
    }

    public static Dataset FromEnvironment() => Load(Environment.GetEnvironmentVariable(EnvironmentVariable)
        ?? throw new InvalidOperationException($"{EnvironmentVariable} is not set."), false);

    public static void Prepare(string source, string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("ESENT benchmarks require Windows.");
        source = ValidateSource(source);
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var manifest = new Manifest { Source = source, SourceHash = Hash(source) };
        var data = new Dataset(directory, manifest);
        var manifestPath = Path.Combine(directory, "manifest.json");
        if (File.Exists(data.EsentPath) || File.Exists(data.SqlitePath) || File.Exists(manifestPath))
            throw new IOException("Dataset files already exist. Choose a new empty directory.");
        manifest.Schema = new MemoryModelProvider().GetXbimSchemaVersion(source);
        if (manifest.Schema == XbimSchemaVersion.Unsupported) throw new InvalidDataException("Unsupported IFC schema.");
        foreach (var backend in new[] { Backend.Esent, Backend.Sqlite })
        {
            Console.WriteLine($"Importing {backend} from {source}...");
            var provider = Provider(backend);
            using var model = new ModelLease(provider, provider.Open(source, manifest.Schema));
            provider.Persist(model.Model, backend == Backend.Esent ? data.EsentPath : data.SqlitePath);
        }
        data.CompletePreparation();
    }

    public static void Resume(string source, string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("ESENT benchmarks require Windows.");
        source = ValidateSource(source);
        directory = Path.GetFullPath(directory);
        var manifest = new Manifest { Source = source, SourceHash = Hash(source) };
        var data = new Dataset(directory, manifest);
        if (File.Exists(Path.Combine(directory, "manifest.json")))
            throw new IOException("A manifest already exists. Resume will not overwrite a prepared dataset.");
        if (!File.Exists(data.EsentPath)) throw new FileNotFoundException("Prepared ESENT database not found.", data.EsentPath);
        if (!File.Exists(data.SqlitePath)) throw new FileNotFoundException("Prepared SQLite database not found.", data.SqlitePath);
        manifest.Schema = new MemoryModelProvider().GetXbimSchemaVersion(source);
        if (manifest.Schema == XbimSchemaVersion.Unsupported) throw new InvalidDataException("Unsupported IFC schema.");
        Console.WriteLine("Resuming with existing databases; their original source cannot be established from a missing manifest. Full verification will run.");
        data.CompletePreparation();
    }

    private void CompletePreparation()
    {
        if (Hash(Manifest.Source) != Manifest.SourceHash) throw new IOException("Source IFC changed during preparation.");
        Manifest.SqliteHash = Hash(SqlitePath);
        VerifyEstablishBaseline();
        if (Hash(Manifest.Source) != Manifest.SourceHash || Hash(SqlitePath) != Manifest.SqliteHash)
            throw new IOException("Source IFC or SQLite database changed during verification.");
        Manifest.EsentHash = Hash(EsentPath);
        var manifestPath = Path.Combine(DirectoryPath, "manifest.json");
        var temporaryPath = Path.Combine(DirectoryPath, Path.GetRandomFileName());
        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                JsonSerializer.Serialize(stream, Manifest, JsonOptions);
            }
            File.Move(temporaryPath, manifestPath);
        }
        finally
        {
            if (temporaryCreated && File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
        Console.WriteLine($"Prepared {DirectoryPath}\nSource SHA-256: {Manifest.SourceHash}\nSchema: {Manifest.Schema}, entities: {Manifest.EntityCount}\nESENT: {new FileInfo(EsentPath).Length:N0} bytes; SQLite: {new FileInfo(SqlitePath).Length:N0} bytes");
    }

    private void VerifyEstablishBaseline()
    {
        using (var memory = Open(Backend.Memory))
        using (var cache = memory.Model.BeginInverseCaching())
        {
            if (memory.Model.SchemaVersion != Manifest.Schema)
                throw new InvalidDataException($"Memory schema differs: expected {Manifest.Schema}, got {memory.Model.SchemaVersion}.");
            Manifest.EntityCount = memory.Model.Instances.Count;
            Manifest.Products = Workloads.Products(memory.Model);
            Manifest.Walls = Workloads.Walls(memory.Model);
            Manifest.ActivatedProducts = Workloads.ActivatedProducts(memory.Model);
            Manifest.Inverses = Workloads.Inverses(memory.Model);
        }
        Console.WriteLine($"Established Memory baseline: entities={Manifest.EntityCount}, product checksum={Manifest.Products}, inverse checksum={Manifest.Inverses}");
        Verify(includeMemory: false);
    }

    public void Verify() => Verify(includeMemory: true);

    private void Verify(bool includeMemory)
    {
        foreach (var backend in new[] { Backend.Memory, Backend.Esent, Backend.Sqlite })
        {
            if (!includeMemory && backend == Backend.Memory) continue;
            using var lease = Open(backend);
            using var types = (lease.Model as SqliteModel)?.BeginTypeCaching();
            using var entities = backend == Backend.Sqlite ? lease.Model.BeginEntityCaching() : null;
            using var cache = lease.Model.BeginInverseCaching();
            if (lease.Model.SchemaVersion != Manifest.Schema)
                throw new InvalidDataException($"{backend} schema differs: expected {Manifest.Schema}, got {lease.Model.SchemaVersion}.");
            Check(lease.Model.Instances.Count, Manifest.EntityCount, backend, "entity count");
            Check(Workloads.Products(lease.Model), Manifest.Products, backend, "product query");
            Check(Workloads.Walls(lease.Model), Manifest.Walls, backend, "wall query");
            Check(Workloads.ActivatedProducts(lease.Model), Manifest.ActivatedProducts, backend, "activated products");
            Check(Workloads.Inverses(lease.Model), Manifest.Inverses, backend, "inverse traversal");
            Console.WriteLine($"Verified {backend}: entities={Manifest.EntityCount}, product checksum={Manifest.Products}, inverse checksum={Manifest.Inverses}");
        }
    }

    public static void Check(long actual, long expected, object label, string workload)
    {
        if (actual != expected) throw new InvalidDataException($"{label} {workload} differs: expected {expected}, got {actual}.");
    }

    public ModelLease Open(Backend backend)
    {
        var provider = Provider(backend);
        var path = backend == Backend.Esent ? EsentPath : backend == Backend.Sqlite ? SqlitePath : Manifest.Source;
        return new ModelLease(provider, provider.Open(path, Manifest.Schema));
    }

    public ModelLease Import(Backend backend)
    {
        var provider = Provider(backend);
        return new ModelLease(provider, provider.Open(Manifest.Source, Manifest.Schema));
    }

    private static IModelProvider Provider(Backend backend) => backend switch
    {
        Backend.Esent => new EsentModelProvider(),
        Backend.Sqlite => new SqliteModelProvider(),
        Backend.Memory => new MemoryModelProvider(),
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    private static string ValidateSource(string source)
    {
        source = Path.GetFullPath(source);
        if (!File.Exists(source)) throw new FileNotFoundException("IFC source not found.", source);
        var extension = Path.GetExtension(source);
        if (string.Equals(extension, ".ifczip", StringComparison.OrdinalIgnoreCase))
            ValidateArchive(source);
        else if (!string.Equals(extension, ".ifc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The input must be a STEP .ifc file or an .ifczip archive.", nameof(source));
        return source;
    }

    private static void ValidateArchive(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var firstModel = archive.Entries.FirstOrDefault(entry =>
        {
            var extension = Path.GetExtension(entry.Name).ToLowerInvariant();
            return extension is ".ifc" or ".stp" or ".step21" or ".ifcxml" or ".stpxml" or ".xml";
        });
        if (firstModel == null || !firstModel.Name.IsStepTextFile())
            throw new InvalidDataException("The first model in the IFCZIP archive must be a STEP .ifc or .stp file supported by all benchmark providers.");
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}

public sealed class ModelLease : IDisposable
{
    private readonly IModelProvider _provider;
    public IModel Model { get; }
    public ModelLease(IModelProvider provider, IModel model) { _provider = provider; Model = model; }
    public void Dispose() { _provider.Close(Model); if (_provider is MemoryModelProvider) Model.Dispose(); }
}

public static class Workloads
{
    public static long Products(IModel model)
    {
        long checksum = 0;
        foreach (var product in model.Instances.OfType<IIfcProduct>()) checksum = unchecked(checksum + product.EntityLabel + 1L);
        return checksum;
    }

    public static long Walls(IModel model)
    {
        long checksum = 0;
        foreach (var wall in model.Instances.OfType("IfcWall", false)) checksum = unchecked(checksum + wall.EntityLabel + 1L);
        return checksum;
    }

    public static long ActivatedProducts(IModel model)
    {
        long checksum = 0;
        foreach (var product in model.Instances.OfType<IIfcProduct>(true))
            checksum = unchecked(checksum + product.EntityLabel + 1L + (product.Name?.ToString().Length ?? 0));
        return checksum;
    }

    public static long Inverses(IModel model)
    {
        long checksum = 0;
        foreach (var product in model.Instances.OfType<IIfcProduct>(true))
        {
            checksum = unchecked(checksum + product.EntityLabel + 1L);
            foreach (var relation in product.IsDefinedBy)
            {
                checksum = unchecked(checksum + relation.EntityLabel + 1L);
                foreach (var definition in relation.RelatingPropertyDefinition.PropertySetDefinitions)
                    checksum = unchecked(checksum + definition.EntityLabel + 1L);
            }
        }
        return checksum;
    }
}
