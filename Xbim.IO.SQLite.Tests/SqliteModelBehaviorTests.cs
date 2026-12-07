using FluentAssertions;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xbim.Common.Exceptions;
using Xbim.Common.ExpressValidation;
using Xbim.Common.Geometry;
using Xbim.Common.Step21;
using Xbim.IO.SQLite.Exceptions;
using Xbim.Ifc;
using Xbim.Ifc2x3.Kernel;
using Xbim.Ifc2x3.ProductExtension;
using Xbim.Ifc2x3.PropertyResource;
using Xbim.Ifc2x3.SharedBldgElements;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.UtilityResource;
using Xbim.IO.Memory;
using Xbim.IO.Step21;
using Xunit;
using Xunit.Abstractions;

namespace Xbim.IO.SQLite.Tests
{
    [Collection("SampleHouse file")]
    public class SqliteModelBehaviorTests
    {
        private readonly ITestOutputHelper log;

        public SqliteModelBehaviorTests(ITestOutputHelper log)
        {
            this.log = log;
        }

        [Theory]
        [InlineData(@"ifcFiles/Entities.ifc", XbimSchemaVersion.Ifc2X3)]
        [InlineData(@"ifcFiles/IFC4x1.ifc", XbimSchemaVersion.Ifc4x1)]
        [InlineData(@"ifcFiles/IFC4x3.ifc", XbimSchemaVersion.Ifc4x3)]
        public void Can_Import_Ifc_File(string ifcFile, XbimSchemaVersion expectedVersion)
        {
            using (var ifcStream = File.Open(ifcFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {

                var dbName = $"{nameof(Can_Import_Ifc_File)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Import_Ifc_File)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    IfcSchemaAccessors.GetVersion(sqlDb.Header.FileSchema.Schemas.First()).Should().Be(expectedVersion);
                    var mf = sqlDb.ModelFactors;
                }

                using (var sqlDb = new SqliteModel($"{nameof(Can_Import_Ifc_File)}"))
                {
                    sqlDb.Open(dbName);
                    sqlDb.Instances.Should().HaveCountGreaterThan(0);
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Import_Deflate_Stream()
        {
            var modelPath = "ifcFiles/Office_MEP.ifczip";
            var dbName = $"{nameof(Can_Import_Deflate_Stream)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);

            using (var sqlDb = new SqliteModel(nameof(Can_Import_Deflate_Stream)))
            {
                sqlDb.Open(dbName);

                using var deflateStream = Unzip(modelPath);
                var maxLabel = sqlDb.ImportStep21(deflateStream);
                IfcSchemaAccessors.GetVersion(sqlDb.Header.FileSchema.Schemas.First()).Should().Be(XbimSchemaVersion.Ifc2X3);
                sqlDb.Instances.Should().NotBeEmpty();

            }
            if (File.Exists(dbName)) File.Delete(dbName);
        }


        [Fact]
        public void Can_Import_GZip_Stream()
        {
            using var decompressedIfcStream = Decompress(@"ifcFiles/GZipped/Entities.ifc.gz");

            var dbName = $"{nameof(Can_Import_GZip_Stream)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            using (var sqlDb = new SqliteModel($"{nameof(Can_Import_GZip_Stream)}"))
            {
                sqlDb.Open(dbName);
                var maxLabel = sqlDb.ImportStep21(decompressedIfcStream);
                IfcSchemaAccessors.GetVersion(sqlDb.Header.FileSchema.Schemas.First()).Should().Be(XbimSchemaVersion.Ifc2X3);
                sqlDb.Instances.Should().NotBeEmpty();

            }
            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Read_All_ModelFactors_From_MemoryModel()
        {
            using (var ifcStream = File.Open(@"ifcFiles/Entities.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using (var sqlDb = new SqliteModel($"{nameof(Can_Read_All_ModelFactors_From_MemoryModel)}"))
                {
                    sqlDb.Open();
                    var maxLabel = sqlDb.ImportStep21(ifcStream);

                    var mf = sqlDb.ModelFactors;
                    mf.OneFoot.Should().BeApproximately(304.80370641306996, 1e-5);
                }

            }
        }

        [Fact]
        public void Can_Get_CountOf_Type()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                using (var sqlDb = new SqliteModel($"{nameof(Can_Get_CountOf_Type)}"))
                {
                    sqlDb.Open();
                    sqlDb.ImportStep21(ifcStream);
                    var count = sqlDb.CountOf<IIfcProduct>();
                    count.Should().Be(75);
                }

            }
        }


        [Fact]
        public void Can_Use_Inverse_Caching()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                using (var sqlDb = new SqliteModel($"{nameof(Can_Use_Inverse_Caching)}"))
                {
                    int GetCount()
                    {
                        return sqlDb.Instances.Where<IIfcObject>(o => o.IsDefinedBy.OfType<IIfcTypeObject>()
                            .FirstOrDefault()?.Name?.ToString()?.ToLower().Contains("wall") ?? false).Count();
                    }

                    bool DummyTest()
                    {
                        return GetCount() == GetCount() &&
                               GetCount() == GetCount();
                    }

                    sqlDb.Open();
                    sqlDb.ImportStep21(ifcStream);
                    var timeWithInverseCaching = 0L;
                    var timeWithNoCaching = 0L;

                    var w = Stopwatch.StartNew();
                    var c = DummyTest();
                    c.Should().BeTrue();
                    w.Stop();
                    timeWithNoCaching = w.ElapsedMilliseconds;

                    using (var cache = sqlDb.BeginInverseCaching())
                    {
                        w.Restart();
                        var a = DummyTest();
                        a.Should().BeTrue();
                        w.Stop();
                        timeWithInverseCaching = w.ElapsedMilliseconds;
                    }

                    log.WriteLine($"Inverse traversal: indexed {timeWithNoCaching} ms, cached {timeWithInverseCaching} ms");
                }
            }
        }


        [Fact]
        public void Using_CountOf_Should_Be_Consistent()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Using_CountOf_Should_Be_Consistent)}.db";
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open();
                    sqlDb.ImportStep21(ifcStream);
                    var count = sqlDb.CountOf<IIfcProduct>();
                    using (var t = sqlDb.BeginTransaction("New instance"))
                    {
                        var instance = sqlDb.Instances.New<IfcWall>();
                        t.Commit();
                    }
                    var countAfter = sqlDb.CountOf<IIfcProduct>();
                    countAfter.Should().Be(count + 1);
                }
            }
        }

        [Fact]
        public void Entities_Are_Cached()
        {
            using (var ifcStream = File.Open(@"ifcFiles/wall.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var dbName = $"{nameof(Entities_Are_Cached)}.db";
                using (var sqlDb = new SqliteModel($"{nameof(Entities_Are_Cached)}"))
                {
                    sqlDb.Open();
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    using var cache = sqlDb.BeginEntityCaching();
                    var walls = sqlDb.Instances.OfType<IIfcWall>().ToList();
                    cache.Size.Should().BeGreaterThan(0);
                }
            }
        }

        //this test ensures deep loading of an entity
        [Fact]
        public void Can_Load_An_Entity_With_All_Properties_Activated()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Load_An_Entity_With_All_Properties_Activated)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Load_An_Entity_With_All_Properties_Activated)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var sw = Stopwatch.StartNew();
                    var brep = sqlDb.Instances.OfType<IIfcFacetedBrep>(true).FirstOrDefault();
                    foreach (var face in brep.Outer.CfsFaces)
                    {
                        foreach (var bound in face.Bounds)
                        {
                            var poly = bound.Bound as IIfcPolyLoop;
                            foreach (var pt in poly.Polygon)
                            {
                                var sum = pt.X + pt.Y;
                            }
                        }
                    }
                    var time = sw.ElapsedMilliseconds;

                }
                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Import_AndExport_IfcModel_With_Object_Level_Fidelity()
        {
            using (var ifcStream = File.Open(@"ifcFiles/wall.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var dbName = $"{nameof(Can_Import_AndExport_IfcModel_With_Object_Level_Fidelity)}.db";
                using (var sqlDb = new SqliteModel($"{nameof(Can_Import_AndExport_IfcModel_With_Object_Level_Fidelity)}"))
                {
                    sqlDb.Open();
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    // Create every object and export
                    using (var f = File.Create($"{nameof(Can_Import_AndExport_IfcModel_With_Object_Level_Fidelity)}.ifc"))
                    {
                        using var tw = new StreamWriter(f);
                        sqlDb.ExportToIfc(tw);
                    }
                }
            }
            //open the file as a memory model and export in entity label order
            //this test is good enough to determine if the content is the same
            using (var mm = MemoryModel.OpenRead(@"ifcFiles/wall.ifc"))
            {
                using (var f = File.Create($"wall_sorted.ifc"))
                {
                    using var tw = new StreamWriter(f);
                    Part21Writer.WriteHeader(mm.Header, tw);
                    foreach (var entity in mm.Instances.OrderBy(i => i.EntityLabel))
                    {
                        tw.WriteLine(entity);
                    }
                    tw.WriteLine("ENDSEC");
                    tw.WriteLine("END-ISO-10303-21;");
                }
            }

            using (var f = File.OpenText($"{nameof(Can_Import_AndExport_IfcModel_With_Object_Level_Fidelity)}.ifc"))
            {
                var ifcWritten = f.ReadToEnd();

                using (var src = File.OpenText("wall_sorted.ifc"))
                {
                    var ifcSource = src.ReadToEnd();
                    ifcSource.Should().Be(ifcWritten);
                }
            }
        }

        [Fact]
        public void Can_Activate_Entities_With_Cast()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Activate_Entities_With_Cast)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Activate_Entities_With_Cast)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var products = sqlDb.Instances.OfType<IIfcProduct>(true);
                    foreach (var product in products.Where(p => p.ObjectPlacement is IIfcLocalPlacement))
                    {
                        product.ObjectPlacement.Activated.Should().BeFalse(); ;
                        var lp = product.ObjectPlacement as IIfcLocalPlacement;

                    }
                }
            }

        }

        [Fact]
        public void Can_Access_Model_Instance_By_Label()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Access_Model_Instance_By_Label)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Access_Model_Instance_By_Label)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var entity = sqlDb.Instances[104];      //the IfcBuilding
                    entity.GetType().Should().BeAssignableTo<IIfcBuilding>();
                    var building = entity as IIfcBuilding;
                    var buildingGuid = building.GlobalId;
                    buildingGuid.Should().Be(new IfcGloballyUniqueId("1o0c33arXF9AEePDXPKIta"));
                    building.OwnerHistory.OwningApplication.ApplicationIdentifier.Should().Be(new Ifc4.MeasureResource.IfcIdentifier("Revit"));

                }
                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Access_Model_Instance_By_Type()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Access_Model_Instance_By_Type)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Access_Model_Instance_By_Type)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var spaces = sqlDb.Instances.OfType<IIfcSpace>(true);
                    spaces.Count().Should().Be(4);

                }
                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Iterate_over_All_Instances()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Iterate_over_All_Instances)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel($"{nameof(Can_Iterate_over_All_Instances)}"))
                {
                    sqlDb.Open(dbName);

                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var all = sqlDb.Instances.ToList();
                    all.Count.Should().Be(44686);

                }
                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public async Task GeometryStore_Persists_Geometries_Instances_And_Regions()
        {
            using var model = new SqliteModel(nameof(GeometryStore_Persists_Geometries_Instances_And_Regions));
            model.Open();
            var store = model.GeometryStore;
            store.IsEmpty.Should().BeTrue();

            var bounds = new XbimRect3D(1, 2, 3, 4, 5, 6);
            var geometryBytes = new byte[] { 0, 0xFF, 0x80, 1 };
            var geometry = new XbimShapeGeometry
            {
                IfcShapeLabel = 11,
                GeometryHash = 23,
                BoundingBox = bounds,
                LocalShapeDisplacement = new XbimVector3D(1, 2, 3)
            };
            ((IXbimShapeGeometryData)geometry).ShapeData = geometryBytes;
            var instance = new XbimShapeInstance(100)
            {
                IfcTypeId = 5,
                IfcProductLabel = 42,
                StyleLabel = 9,
                RepresentationContext = 7,
                Transformation = new XbimMatrix3D { OffsetX = 12 },
                BoundingBox = bounds
            };
            var regions = new XbimRegionCollection { ContextLabel = 7 };
            regions.Add(new XbimRegion("test", bounds, 42, new XbimMatrix3D()));

            using (var initialiser = store.BeginInit())
            {
                var geometryLabel = initialiser.AddShapeGeometry(geometry);
                var instanceLabel = initialiser.AddShapeInstance(instance, geometryLabel);
                instanceLabel.Should().Be(instance.InstanceLabel);
                instanceLabel.Should().BeGreaterThan(0);
                initialiser.AddRegions(regions).Should().Be(2);
                initialiser.Commit();
            }

            store.IsEmpty.Should().BeFalse();
            using (var reader = store.BeginRead())
            {
                var storedInstance = reader.ShapeInstances.Single();
                storedInstance.IfcProductLabel.Should().Be(42);
                storedInstance.ShapeGeometryLabel.Should().Be(geometry.ShapeLabel);
                storedInstance.Transformation.OffsetX.Should().Be(12);
                storedInstance.BoundingBox.Should().Be(bounds);
                var storedGeometry = reader.ShapeGeometryOfInstance(storedInstance);
                storedGeometry.ToByteArray().Should().Equal(geometryBytes);
                storedGeometry.GeometryHash.Should().Be(23);
                storedGeometry.LocalShapeDisplacement.Value.Should().Be(new XbimVector3D(1, 2, 3));
                reader.ShapeGeometry(geometry.ShapeLabel).ReferenceCount.Should().Be(1);
                reader.ShapeInstancesOfContext(7).Should().ContainSingle();
                reader.ShapeInstancesOfEntity(42).Should().ContainSingle();
                reader.ShapeInstancesOfEntityType(5).Should().ContainSingle();
                reader.ShapeInstancesOfStyle(9).Should().ContainSingle();
                reader.ShapeInstancesOfGeometry(geometry.ShapeLabel).Should().ContainSingle();
                reader.ShapeGeometries.Should().ContainSingle().Which.ShapeLabel.Should().Be(geometry.ShapeLabel);
                reader.StyleIds.Should().Contain(9);
                reader.ContextIds.Should().ContainSingle().Which.Should().Be(7);
                reader.BoundingBox(42).Should().Be(bounds);
                reader.ContextRegions.Should().ContainSingle().Which.ContextLabel.Should().Be(7);
                ((IXbimShapeGeometryData)regions).ShapeLabel.Should().Be(2);
            }

            using (store.BeginInit())
            {
            }
            store.IsEmpty.Should().BeFalse();

            using var databaseImage = new MemoryStream();
            model.Save(databaseImage);
            databaseImage.Position = 0;
            using var restoredModel = new SqliteModel("GeometryStoreStreamRestore");
            await restoredModel.OpenReadOnly(databaseImage);
            restoredModel.GeometryStore.IsEmpty.Should().BeFalse();
            using var restoredReader = restoredModel.GeometryStore.BeginRead();
            restoredReader.ShapeGeometry(geometry.ShapeLabel).ToByteArray().Should().Equal(geometryBytes);
            Action beginInit = () => restoredModel.GeometryStore.BeginInit();
            beginInit.Should().Throw<InvalidOperationException>();
        }

        [Fact]
        public void GeometryStore_Persists_Regions_In_FileBacked_Model()
        {
            var databasePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
            try
            {
                using (var model = new SqliteModel("GeometryStoreFileSource"))
                {
                    model.Open(databasePath);
                    using var initialiser = model.GeometryStore.BeginInit();
                    var regions = new XbimRegionCollection { ContextLabel = 44 };
                    initialiser.AddRegions(regions).Should().Be(1);
                    initialiser.Commit();
                    model.GeometryStore.IsEmpty.Should().BeFalse();
                }

                using (var restoredModel = new SqliteModel("GeometryStoreFileRestore"))
                {
                    restoredModel.Open(databasePath);
                    using var reader = restoredModel.GeometryStore.BeginRead();
                    reader.ContextIds.Should().ContainSingle().Which.Should().Be(44);
                }
            }
            finally
            {
                if (File.Exists(databasePath))
                    File.Delete(databasePath);
            }
        }

        [Fact]
        public async Task Can_Open_ReadOnly_Database_From_StreamAsync()
        {

            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open, FileAccess.Read))
            {
                var dbName = $"{nameof(Can_Open_ReadOnly_Database_From_StreamAsync)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                //create a stream we can import
                using (var sqlDb = new SqliteModel($"{nameof(Can_Open_ReadOnly_Database_From_StreamAsync)}"))
                {
                    sqlDb.Open(dbName);
                    sqlDb.ImportStep21(ifcStream).Should().BeGreaterThan(0);
                }
                using (var dbStream = File.Open(dbName, FileMode.Open, FileAccess.Read))
                using (var savedStream = new MemoryStream())
                {
                    using (var db = new SqliteModel($"{nameof(Can_Open_ReadOnly_Database_From_StreamAsync)}"))
                    {
                        await db.OpenReadOnly(dbStream);
                        db.Instances.Count.Should().Be(44686);
                        db.Instances[104].EntityLabel.Should().Be(104);
                        var builder = new SqliteConnectionStringBuilder { ConnectionString = db.ConnectionString };
                        builder.DataSource.Should().Contain("mode=memory");
                        db.Save(savedStream);
                    }

                    savedStream.Position = 0;
                    using (var roundTrippedDb = new SqliteModel($"{nameof(Can_Open_ReadOnly_Database_From_StreamAsync)}_RoundTrip"))
                    {
                        await roundTrippedDb.OpenReadOnly(savedStream);
                        roundTrippedDb.Instances.Count.Should().Be(44686);
                    }
                }



            }
            //the temporary file should now be deleted
        }

        [Fact]
        public void Can_Retrieve_In_MultiThreading()
        {
            var dbName = @"ifcFiles/sampleHouse.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            using (var ifcStream = File.Open(@"ifcFiles/sampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {

                using (var sqlDb = new SqliteModel($"{nameof(Can_Retrieve_In_MultiThreading)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    maxLabel.Should().BeGreaterThan(0);
                }
            }
            var activations = new Dictionary<int, int>();
            using (var sqlDb = new SqliteModel($"{nameof(Can_Retrieve_In_MultiThreading)}"))
            {
                sqlDb.Open(dbName, pooling: true);
                sqlDb.OnActivated += (l, t) =>
                {
                    if (activations.TryGetValue(l, out var label)) activations[l] = label + 1;
                    else activations.Add(l, 1);
                };
                int synchronousTot = 0;
                sqlDb.SetOptimalActivationDepthsForGeometry(); //takes about 50% of retrieval times
                var sw = Stopwatch.StartNew();

                var breps = sqlDb.Instances.OfType<IIfcFacetedBrep>().ToList();
                foreach (var brep in breps)
                {
                    foreach (var face in brep.Outer.CfsFaces)
                    {
                        foreach (var bound in face.Bounds)
                        {
                            var polyLoop = bound.Bound as IIfcPolyLoop;

                            foreach (var point in polyLoop.Polygon)
                            {
                                synchronousTot += (int)point.X;
                            }
                        }
                    }
                }
                var syncro = sw.ElapsedMilliseconds;
                var activated = activations.OrderByDescending(e => e.Value);

                int inParallelTot = 0;

                sw.Restart();
                Parallel.ForEach(sqlDb.Instances.OfType<IIfcFacetedBrep>(), brep =>
                    {
                        foreach (var face in brep.Outer.CfsFaces)
                        {
                            foreach (var bound in face.Bounds)
                            {
                                var polyLoop = bound.Bound as IIfcPolyLoop;

                                foreach (var point in polyLoop.Polygon)
                                {
                                    Interlocked.Add(ref inParallelTot, (int)point.X);
                                }
                            }
                        }

                    });

                sw.Stop();
                var parallel = sw.ElapsedMilliseconds;
                inParallelTot.Should().Be(synchronousTot);
                syncro.Should().BeGreaterThan(parallel);

                log.WriteLine($"Synchronous execution: {syncro}ms, Parallel execution: {parallel}ms");
            }
        }

        [Fact]
        public void Can_Retrieve_In_MultiThreading_From_InMemory_Database()
        {
            using var ifcStream = File.Open(@"ifcFiles/sampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sqlDb = new SqliteModel(nameof(Can_Retrieve_In_MultiThreading_From_InMemory_Database));
            sqlDb.Open(null);
            sqlDb.ImportStep21(ifcStream).Should().BeGreaterThan(0);

            var expected = sqlDb.Instances.OfType<IIfcFacetedBrep>().ToList().Count;
            expected.Should().BeGreaterThan(0);

            var total = 0;
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            Parallel.For(0, 8, _ =>
            {
                try
                {
                    foreach (var brep in sqlDb.Instances.OfType<IIfcFacetedBrep>())
                    {
                        brep.Outer.CfsFaces.Count().Should().BeGreaterThan(0);
                        Interlocked.Increment(ref total);
                    }
                }
                catch (Exception e) { errors.Add(e); }
            });
            errors.Should().BeEmpty();
            total.Should().Be(expected * 8);
        }

        [Fact]
        public void Disposing_Database_After_Concurrent_Use_Does_Not_Throw()
        {
            using var ifcStream = File.Open(@"ifcFiles/sampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read);
            var sqlDb = new SqliteModel(nameof(Disposing_Database_After_Concurrent_Use_Does_Not_Throw));
            sqlDb.Open(null);
            sqlDb.ImportStep21(ifcStream);
            Parallel.ForEach(sqlDb.Instances.OfType<IIfcFacetedBrep>().ToList(), brep => _ = brep.Outer.CfsFaces.Count());
            Action dispose = () => sqlDb.Dispose();
            dispose.Should().NotThrow();
        }

        [Fact]
        public void Can_Deep_activate_from_top()
        {
            var dbName = @"ifcFiles/sampleHouse.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            using (var ifcStream = File.Open(@"ifcFiles/sampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {

                using (var sqlDb = new SqliteModel($"{nameof(Can_Retrieve_In_MultiThreading)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    maxLabel.Should().BeGreaterThan(0);
                }
            }
            using (var sqlDb = new SqliteModel($"{nameof(Can_Retrieve_In_MultiThreading)}"))
            {
                sqlDb.Open(dbName, pooling: true);
                var sw = Stopwatch.StartNew();

                sqlDb.AddActivationDepth<IIfcProduct>(2);
                var products = sqlDb.Instances.OfType<IIfcProduct>(true);
                products.Should().AllSatisfy(p => p.Activated.Should().BeTrue());

                var representations = products.Select(p => p.Representation).Where(r => r is not null);
                representations.Should().AllSatisfy(r => r.Activated.Should().BeTrue());

                var placements = products.Select(p => p.ObjectPlacement).Where(p => p is not null);
                placements.Should().AllSatisfy(p => p.Activated.Should().BeTrue());
            }
        }

        [Fact]
        public void Can_Activate_Across_Schemas()
        {
            var dbName = @"ifcFiles/activate_sampleHouse.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            using (var ifcStream = File.Open(@"ifcFiles/sampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read))
            {

                using (var sqlDb = new SqliteModel($"{nameof(Can_Activate_Across_Schemas)}"))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    maxLabel.Should().BeGreaterThan(0);
                }
            }
            using (var sqlDb = new SqliteModel($"{nameof(Can_Activate_Across_Schemas)}"))
            {
                sqlDb.Open(dbName, pooling: true);
                var sw = Stopwatch.StartNew();

                sqlDb.AddActivationDepth<IIfcProduct>(2);
                var products = sqlDb.Instances.OfType<Ifc4x3.RoadDomain.IfcRoad>(true).Should();

                // Should not throw
            }
        }

        [Fact]
        public void Can_Commit_Entity_Modifications()
        {

            const string buildingDescription = "test test";
            const string buildingName = "test";

            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Commit_Entity_Modifications)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var building = sqlDb.Instances[104] as IIfcBuilding;
                    var name = building.Name.Value.ToString();
                    using (var txn = sqlDb.BeginTransaction())
                    {
                        building.Name = buildingName;
                        building.Description = buildingDescription;
                        txn.Commit();
                    }
                }

                // opening the DB again, we should find the persisted modification
                using (var sqlDb = new SqliteModel())
                {
                    sqlDb.Open(dbName);
                    var building = sqlDb.Instances[104] as IIfcBuilding;
                    building.Name.Value.ToString().Should().Be(buildingName);
                    building.Description.Value.ToString().Should().Be(buildingDescription);
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Rollback_Entity_Modifications()
        {
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Commit_Entity_Modifications)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var building = sqlDb.Instances[104] as IIfcBuilding;
                    var name = building.Name.Value.ToString();
                    using (var txn = sqlDb.BeginTransaction())
                    {
                        building.Name = "test";
                        txn.RollBack();
                    }
                }

                // opening the DB again, we should find the persisted modification
                using (var sqlDb = new SqliteModel())
                {
                    sqlDb.Open(dbName);
                    var building = sqlDb.Instances[104] as IIfcBuilding;
                    building.Name.Value.ToString().Should().Be("");
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Add_Properties()
        {
            const string pSetName = "test test";
            const string propName = "test";
            const string propValue = "test";

            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Add_Properties)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    var create = new EntityCreator(sqlDb);

                    using (var txn = sqlDb.BeginTransaction())
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            var building = sqlDb.Instances[104] as IIfcBuilding;
                            var pSet = create.PropertySet(ps => ps.Name = pSetName);
                            pSet.HasProperties.Add(
                                create.PropertySingleValue(p =>
                                {
                                    p.Name = propName;
                                    p.NominalValue = new Ifc4.MeasureResource.IfcText(propValue);
                                }));
                            create.RelDefinesByProperties(r =>
                            {
                                r.RelatedObjects.Add(building);
                                r.RelatingPropertyDefinition = pSet;
                            });
                            var building2 = sqlDb.Instances[104] as IIfcBuilding;

                        }
                        txn.Commit();
                    }
                }

                // opening the DB again, we should find the persisted modification
                using (var sqlDb = new SqliteModel())
                {
                    sqlDb.Open(dbName);
                    var building = sqlDb.Instances[104] as IIfcBuilding;
                    var set = building.IsDefinedBy
                        .SelectMany(rel => rel.RelatingPropertyDefinition.PropertySetDefinitions)
                        .OfType<IIfcPropertySet>().Where(set => set.Name == pSetName);
                    set.Should().HaveCount(2);
                    var prop = set.First()
                        .HasProperties.FirstOrDefault
                            (p => p.Name == propName);
                    prop.Should().NotBeNull();
                    prop.Name.Value.Should().Be(propValue);
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }


        [Fact]
        public void Can_Create_New_Entity()
        {

            int id = 0;
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Create_New_Entity)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    using (var txn = sqlDb.BeginTransaction())
                    {
                        var wall = sqlDb.Instances.New<IfcWall>();
                        wall.Should().NotBeNull();
                        id = wall.EntityLabel;
                        txn.Commit();
                    }
                }

                using (var sqlDb = new SqliteModel())
                {
                    sqlDb.Open(dbName);
                    var wall = sqlDb.Instances
                        .FirstOrDefault(e => e.EntityLabel == id) as IIfcWall;
                    wall.Should().NotBeNull();
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_Rollback_Create_New_Entity()
        {
            int id = 0;
            using (var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open))
            {
                var dbName = $"{nameof(Can_Rollback_Create_New_Entity)}.db";
                if (File.Exists(dbName)) File.Delete(dbName);
                using (var sqlDb = new SqliteModel(dbName))
                {
                    sqlDb.Open(dbName);
                    var maxLabel = sqlDb.ImportStep21(ifcStream);
                    using (var txn = sqlDb.BeginTransaction())
                    {
                        var wall = sqlDb.Instances.New<IfcWall>();
                        wall.Should().NotBeNull();
                        id = wall.EntityLabel;
                        txn.RollBack();
                    }
                }

                using (var sqlDb = new SqliteModel())
                {
                    sqlDb.Open(dbName);
                    var wall = sqlDb.Instances
                        .FirstOrDefault(e => e.EntityLabel == id);
                    wall.Should().BeNull();
                }

                if (File.Exists(dbName)) File.Delete(dbName);
            }
        }

        [Fact]
        public void Can_compute_entity_size()
        {
            using var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open);
            var dbName = $"{nameof(Can_compute_entity_size)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            using (var sqlDb = new SqliteModel(dbName))
            {
                sqlDb.Open(dbName);
                sqlDb.ImportStep21(ifcStream);

                var elements = sqlDb.Instances.OfType<IIfcElement>().Select(e => e.EntityLabel).ToList();

                var w = Stopwatch.StartNew();
                var elementSizes = sqlDb.GetNodesDeepSize(elements);
                w.Stop();
                log.WriteLine($"Element sizes for {elementSizes.Count} elements computed in {w.ElapsedMilliseconds}ms");

                elementSizes.Values.Should().AllSatisfy(size => size.Should().BeGreaterThan(0));
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }


        [Fact]
        public void Can_Delete_Entity()
        {
            using var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open);
            var dbName = $"{nameof(Can_Delete_Entity)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            IfcWall deleted;
            using (var sqlDb = new SqliteModel(dbName))
            {
                sqlDb.Open(dbName);
                var maxLabel = sqlDb.ImportStep21(ifcStream);
                using (var txn = sqlDb.BeginTransaction())
                using (sqlDb.BeginEntityCaching())
                {
                    deleted = sqlDb.Instances.FirstOrDefault<IfcWall>();
                    var rels = deleted.IsDefinedByProperties.ToList();
                    sqlDb.Delete(deleted);

                    // entity should not be available
                    sqlDb.Instances.OfType<IfcWall>().Should().NotContain(w => w.EntityLabel == deleted.EntityLabel);
                    rels.SelectMany(r => r.RelatedObjects).Where(o => o.EntityLabel == deleted.EntityLabel).Should().BeEmpty();

                    var exc = Assert.Throws<XbimException>(() => sqlDb.Instances[deleted.EntityLabel]);
                    exc.Should().NotBeNull();

                    txn.Commit();
                }
            }

            // should be persisted
            using (var sqlDb = new SqliteModel())
            {
                sqlDb.Open(dbName);
                var wall = sqlDb.Instances
                    .FirstOrDefault(e => e.EntityLabel == deleted.EntityLabel);
                wall.Should().BeNull();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Delete_List_of_Entities()
        {
            using var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open);
            var dbName = $"{nameof(Can_Delete_List_of_Entities)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);
            HashSet<int> deleted;
            using (var sqlDb = new SqliteModel(dbName))
            {
                sqlDb.Open(dbName);
                var maxLabel = sqlDb.ImportStep21(ifcStream);
                using (var txn = sqlDb.BeginTransaction())
                using (sqlDb.BeginEntityCaching())
                {
                    var walls = sqlDb.Instances.OfType<IfcWall>().ToArray();
                    sqlDb.Delete(walls);
                    deleted = walls.Select(w => w.EntityLabel).ToHashSet();

                    // entities should not be available
                    sqlDb.Instances.OfType<IfcWall>().Should().BeEmpty();

                    txn.Commit();
                }
            }

            // should be persisted
            using (var sqlDb = new SqliteModel())
            {
                sqlDb.Open(dbName);
                var wall = sqlDb.Instances.OfType<IfcWall>().Should().BeEmpty();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Delete_All_Properties_and_Quantities()
        {
            using var ifcStream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open);
            var dbName = $"{nameof(Can_Delete_All_Properties_and_Quantities)}.db";
            if (File.Exists(dbName)) File.Delete(dbName);

            using var model = new SqliteModel(dbName);
            model.Open(dbName);
            model.ImportStep21(ifcStream);
            var v = new Validator() { ValidateLevel = Common.Enumerations.ValidationFlags.All };
            int errorsBefore = 0;

            using (model.BeginEntityCaching())
            {
                using (model.BeginTypeCaching())
                using (model.BeginInverseCaching())
                { 
                    errorsBefore = v.Validate(model).Count();
                }

                using var txn = model.BeginTransaction();

                // relations
                model.Delete(model.Instances.OfType<IIfcRelDefinesByProperties>().ToArray());

                // property and quantity sets
                model.Delete(model.Instances.OfType<IIfcPropertySetDefinition>().ToArray());

                // properties
                model.Delete(model.Instances.OfType<IIfcPropertyAbstraction>().ToArray());

                // quantities
                model.Delete(model.Instances.OfType<IIfcPhysicalQuantity>().ToArray());
                txn.Commit();
            }

            model.Instances.OfType<IIfcRelDefinesByProperties>().Should().BeEmpty();
            model.Instances.OfType<IIfcPropertySetDefinition>().Should().BeEmpty();
            model.Instances.OfType<IIfcPropertyAbstraction>().Should().BeEmpty();
            model.Instances.OfType<IIfcPhysicalQuantity>().Should().BeEmpty();

            using (model.BeginTypeCaching())
            using (model.BeginInverseCaching())
            {
                var errors = v.Validate(model).ToList();
                errors.Count.Should().Be(errorsBefore);
            }
        }

        [Fact]
        public void Can_Replace_Type_in_Model()
        {
            using var model = GivenModelWithProxies(nameof(Can_Replace_Type_in_Model) + ".db");
            //using var cache = model.BeginEntityCaching();
            using var txn = model.BeginTransaction("Type replacement");

            var errors = new List<IModelError>();
            model.OnModelError += err => { errors.Add(err); };

            var proxyType = model.Instances.FirstOrDefault<IfcBuildingElementProxyType>();
            var rel = proxyType.ObjectTypeOf.ToList();
            
            var wallType = model.Replace(proxyType, "IfcWallType") as IfcWallType;
             wallType.Should().NotBeNull();
            wallType.Name.Should().NotBeNull();
            wallType.Name.ToString().Should().Be("Proxy Type");
            wallType.HasPropertySets.Should().NotBeEmpty();

            var proxies = model.Instances.OfType<IfcBuildingElementProxy>();
            var walls = new List<IfcWall>();
            foreach (var proxy in proxies)
            {
                var wall = model.Replace(proxy, "IfcWall") as IfcWall;
                wall.Name.Should().NotBeNull();
                walls.Add(wall);
            }

             txn.Commit();

            model.Instances.OfType<IfcBuildingElementProxy>().Should().BeEmpty();
            model.Instances.OfType<IfcBuildingElementProxyType>().Should().BeEmpty();
            model.Instances.Where<IIfcRelDefinesByType>(r => r.RelatingType == proxyType).Should().BeEmpty();
            errors.Should().BeEmpty();
        }

        private static SqliteModel GivenModelWithProxies(string dbName)
        {
            var tmp = Path.ChangeExtension(dbName, "ifc");
            if (File.Exists(dbName)) File.Delete(dbName);
            if (File.Exists(tmp)) File.Delete(tmp);

            using var model = IfcStore.Create(new XbimEditorCredentials
            {
                ApplicationDevelopersName = "Xbim Team",
                ApplicationFullName = "Test",
                ApplicationIdentifier = "Test",
                ApplicationVersion = "0.0",
                EditorsFamilyName = "Team",
                EditorsGivenName = "Dream",
                EditorsOrganisationName = "Xbim"
            }, XbimSchemaVersion.Ifc2X3, XbimStoreType.InMemoryModel);
            using var txn = model.BeginTransaction();

            var i = model.Instances;
            var proxyType = i.New<IfcBuildingElementProxyType>(p =>
            {
                p.Name = "Proxy Type";
                p.PredefinedType = Ifc2x3.ProductExtension.IfcBuildingElementProxyTypeEnum.USERDEFINED;
                p.ElementType = "Custom_Type";
                p.HasPropertySets.Add(i.New<IfcPropertySet>(ps =>
                {
                    ps.Name = "Proxy Pset";
                    ps.HasProperties.Add(i.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "Proxy Property";
                        p.NominalValue = new Ifc2x3.MeasureResource.IfcLabel("Proxy Value");
                    }));
                }));
            });

            var typeRel = i.New<IfcRelDefinesByType>(r => r.RelatingType = proxyType);

            var proxies = Enumerable.Range(1, 10).Select(id =>
            {
                var proxy = i.New<IfcBuildingElementProxy>(p => p.Name = $"Proxy {id}");
                typeRel.RelatedObjects.Add(proxy);
                return proxy;
            }).ToList();
            proxies.Should().NotBeEmpty();

            txn.Commit();

            model.SaveAs(tmp);

            var sqlDb = new SqliteModel(dbName);
            sqlDb.Open(dbName);
            using var data = File.OpenRead(tmp);
            sqlDb.ImportStep21(data);
            return sqlDb;
        }

        private static GZipStream Decompress(string filePath)
        {
            FileStream inFile = File.OpenRead(filePath);
            return new GZipStream(inFile, CompressionMode.Decompress);
        }

        private Stream Unzip(string modelPath)
        {
            var inputStream = File.OpenRead(modelPath);
            ZipArchive zipArchive = new(inputStream, ZipArchiveMode.Read);
            ZipArchiveEntry zipArchiveEntry = zipArchive.Entries.FirstOrDefault((ZipArchiveEntry z) => z.Name.IsStepTextFile());
            return zipArchiveEntry.Open();
        }

    }
}
