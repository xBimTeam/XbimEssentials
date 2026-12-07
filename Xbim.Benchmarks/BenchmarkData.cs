using System;
using System.IO;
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
        source = Path.GetFullPath(source);
        directory = Path.GetFullPath(directory);
        if (!File.Exists(source)) throw new FileNotFoundException("IFC source not found.", source);
        if (!string.Equals(Path.GetExtension(source), ".ifc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The input must be an uncompressed STEP .ifc file.", nameof(source));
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
        if (Hash(source) != manifest.SourceHash) throw new IOException("Source IFC changed during preparation.");
        manifest.SqliteHash = Hash(data.SqlitePath);
        data.VerifyEstablishBaseline();
        manifest.EsentHash = Hash(data.EsentPath);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
        Console.WriteLine($"Prepared {directory}\nSource SHA-256: {manifest.SourceHash}\nSchema: {manifest.Schema}, entities: {manifest.EntityCount}\nESENT: {new FileInfo(data.EsentPath).Length:N0} bytes; SQLite: {new FileInfo(data.SqlitePath).Length:N0} bytes");
    }

    private void VerifyEstablishBaseline()
    {
        using (var memory = Open(Backend.Memory))
        using (var cache = memory.Model.BeginInverseCaching())
        {
            Manifest.EntityCount = memory.Model.Instances.Count;
            Manifest.Products = Workloads.Products(memory.Model);
            Manifest.Walls = Workloads.Walls(memory.Model);
            Manifest.ActivatedProducts = Workloads.ActivatedProducts(memory.Model);
            Manifest.Inverses = Workloads.Inverses(memory.Model);
        }
        Verify();
    }

    public void Verify()
    {
        foreach (var backend in new[] { Backend.Memory, Backend.Esent, Backend.Sqlite })
        {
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
