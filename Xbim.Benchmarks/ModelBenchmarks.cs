using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Xbim.Common;
using Xbim.Ifc4.Interfaces;
using Xbim.IO.SQLite;

namespace Xbim.Benchmarks;

public class OpenBenchmarks
{
    private Dataset _data;
    private ModelLease _lease;
    [Params(Backend.Esent, Backend.Sqlite)] public Backend Backend { get; set; }
    [GlobalSetup] public void Setup() => _data = Dataset.FromEnvironment();
    [Benchmark] public void OpenDatabase() => _lease = _data.Open(Backend);
    [IterationCleanup] public void Cleanup() { _lease?.Dispose(); _lease = null; }
}

public class ImportBenchmarks
{
    private Dataset _data;
    private ModelLease _lease;
    [Params(Backend.Esent, Backend.Sqlite, Backend.Memory)] public Backend Backend { get; set; }
    [GlobalSetup] public void Setup() => _data = Dataset.FromEnvironment();
    [Benchmark] public void ImportIfc() => _lease = _data.Import(Backend);
    [IterationCleanup]
    public void Cleanup()
    {
        if (_lease == null) return;
        try { Dataset.Check(_lease.Model.Instances.Count, _data.Manifest.EntityCount, Backend, "import entity count"); }
        finally { _lease.Dispose(); _lease = null; }
    }
}

public class QueryBenchmarks
{
    private Dataset _data;
    private ModelLease _lease;
    private readonly List<IDisposable> _caches = new();

    [Params(Scenario.EsentDefault, Scenario.EsentInverse, Scenario.SqliteDefault, Scenario.SqliteInverse,
        Scenario.SqliteType, Scenario.SqliteEntity, Scenario.SqliteGreedy, Scenario.SqliteCombined,
        Scenario.SqliteInverseType, Scenario.SqliteInverseEntity, Scenario.SqliteTypeEntity, Scenario.SqliteAllCaches,
        Scenario.SqliteGreedyInverse, Scenario.SqliteGreedyType, Scenario.SqliteGreedyEntity,
        Scenario.SqliteGreedyInverseType, Scenario.SqliteGreedyInverseEntity, Scenario.SqliteGreedyTypeEntity,
        Scenario.SqliteFlex, Scenario.SqliteFlexAllCaches, Scenario.MemoryDefault, Scenario.MemoryInverse)]
    public Scenario Scenario { get; set; }

    [GlobalSetup] public void GlobalSetup() => _data = Dataset.FromEnvironment();

    [IterationSetup(Targets = new[] { nameof(Products), nameof(Walls), nameof(ActivatedProducts), nameof(InversesFirst) })]
    public void OpenFresh()
    {
        _lease = _data.Open(BackendFor(Scenario));
        if (Scenario is Scenario.SqliteGreedy or Scenario.SqliteCombined or Scenario.SqliteGreedyInverse
            or Scenario.SqliteGreedyType or Scenario.SqliteGreedyEntity or Scenario.SqliteGreedyInverseType
            or Scenario.SqliteGreedyInverseEntity or Scenario.SqliteGreedyTypeEntity)
            ((SqliteModel)_lease.Model).AddActivationDepth<IIfcProduct>(2);
        if (Scenario is Scenario.SqliteFlex or Scenario.SqliteFlexAllCaches)
        {
            var model = (SqliteModel)_lease.Model;
            model.AddActivationDepth<IIfcRelDefinesByProperties>(2);
            model.AddActivationDepth<IIfcRelDefinesByType>(2);
            model.AddActivationDepth<IIfcRelAssociatesClassification>(2);
            model.AddActivationDepth<IIfcRelAggregates>(2);
        }
    }

    [IterationSetup(Target = nameof(InversesWarm))]
    public void OpenWarm()
    {
        OpenFresh();
        ConfigureCaches();
        Verify(Workloads.Inverses(_lease.Model), _data.Manifest.Inverses, "warm inverse traversal");
    }

    [Benchmark]
    public long Products()
    {
        ConfigureCaches();
        return Verify(Workloads.Products(_lease.Model), _data.Manifest.Products, "product query");
    }

    [Benchmark]
    public long Walls()
    {
        ConfigureCaches();
        return Verify(Workloads.Walls(_lease.Model), _data.Manifest.Walls, "wall query");
    }

    [Benchmark]
    public long ActivatedProducts()
    {
        ConfigureCaches();
        return Verify(Workloads.ActivatedProducts(_lease.Model), _data.Manifest.ActivatedProducts, "activated products");
    }

    [Benchmark]
    public long InversesFirst()
    {
        ConfigureCaches();
        return Verify(Workloads.Inverses(_lease.Model), _data.Manifest.Inverses, "first inverse traversal");
    }

    [Benchmark]
    public long InversesWarm() => Verify(Workloads.Inverses(_lease.Model), _data.Manifest.Inverses, "warm inverse traversal");

    [IterationCleanup]
    public void Cleanup()
    {
        for (var i = _caches.Count - 1; i >= 0; i--) _caches[i].Dispose();
        _caches.Clear();
        _lease?.Dispose();
        _lease = null;
    }

    private void ConfigureCaches()
    {
        if (Scenario is Scenario.EsentInverse or Scenario.MemoryInverse or Scenario.SqliteInverse
            or Scenario.SqliteInverseType or Scenario.SqliteInverseEntity or Scenario.SqliteAllCaches
            or Scenario.SqliteGreedyInverse or Scenario.SqliteGreedyInverseType
            or Scenario.SqliteGreedyInverseEntity or Scenario.SqliteCombined or Scenario.SqliteFlexAllCaches)
            _caches.Add(_lease.Model.BeginInverseCaching());
        if (Scenario is Scenario.SqliteType or Scenario.SqliteInverseType or Scenario.SqliteTypeEntity
            or Scenario.SqliteAllCaches or Scenario.SqliteGreedyType or Scenario.SqliteGreedyInverseType
            or Scenario.SqliteGreedyTypeEntity or Scenario.SqliteCombined or Scenario.SqliteFlexAllCaches)
            _caches.Add(((SqliteModel)_lease.Model).BeginTypeCaching());
        if (Scenario is Scenario.SqliteEntity or Scenario.SqliteInverseEntity or Scenario.SqliteTypeEntity
            or Scenario.SqliteAllCaches or Scenario.SqliteGreedyEntity or Scenario.SqliteGreedyInverseEntity
            or Scenario.SqliteGreedyTypeEntity or Scenario.SqliteCombined or Scenario.SqliteFlexAllCaches)
            _caches.Add(_lease.Model.BeginEntityCaching());
    }

    private long Verify(long actual, long expected, string workload)
    {
        Dataset.Check(actual, expected, Scenario, workload);
        return actual;
    }

    private static Backend BackendFor(Scenario scenario) => scenario switch
    {
        Scenario.EsentDefault or Scenario.EsentInverse => Backend.Esent,
        Scenario.MemoryDefault or Scenario.MemoryInverse => Backend.Memory,
        _ => Backend.Sqlite
    };
}
