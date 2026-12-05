using FluentAssertions;
using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GeometryDatabase = Xbim.IO.SQLite.SqliteGeometryDatabase;
using Xunit;
using Xunit.Abstractions;

namespace Xbim.IO.SQLite.Tests
{
#pragma warning disable CS0618 // Type or member is obsolete (GeometryDatabase)
    public class GeometryDatabaseTests
    {
        private readonly ITestOutputHelper output;

        public GeometryDatabaseTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [Fact]
        public void Can_Open_InMemory_Geometry_Database()
        {
            using var ifcGraphDb = new GeometryDatabase("GeometryDatabase");
            ifcGraphDb.Open(); //open an in memory database
            var dbVersion = ifcGraphDb.DatabaseVersion;
            dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
        }

        [Fact]
        public async Task Can_Save_And_Open_ReadOnly_Geometry_Database_From_Stream()
        {
            using var source = new GeometryDatabase("GeometryStreamSource");
            source.Open();
            using (var connection = source.GetConnection())
                source.AddShape(connection, 42, 7, Encoding.ASCII.GetBytes("shape data")).Should().Be(1);

            using var stream = new MemoryStream();
            source.Save(stream);
            stream.Position = 0;

            using var restored = new GeometryDatabase("GeometryStreamRestored");
            await restored.OpenReadOnly(stream);
            using var restoredConnection = restored.GetConnection();
            restored.GetShapeData(restoredConnection, 42).Should().BeEquivalentTo(Encoding.ASCII.GetBytes("shape data"));
        }

        [Fact]
        public void Can_Open_Database_Read_Only()
        {
            using (var db = new GeometryDatabase("ReadonlyDatabase"))
            {
                db.Open("DbFiles/readonly.db", true);
                var dbVersion = db.DatabaseVersion;
                dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
                var connection = db.GetConnection();
                Assert.Throws<SqliteException>(() => db.AddShape(connection, 1, 20, new byte[20]));
            }
        }

        [Fact]
        public void Can_Create_And_Close_FileBased_Geometry_Database()
        {
            var dbName = $"{nameof(Can_Create_And_Close_FileBased_Geometry_Database)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var db = new GeometryDatabase("GraphDatabase"))
            {
                db.Open(dbName);
                var dbVersion = db.DatabaseVersion;
                dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
                var connection = db.GetConnection();
                using (var txn = connection.BeginTransaction())
                {
                    File.Exists(dbName).Should().BeTrue();
                    db.AddShape(connection, 1, 20, Encoding.ASCII.GetBytes("Some shape")).Should().Be(1);
                    //update 
                    db.AddShape(connection, 2, 10, Encoding.ASCII.GetBytes("Better shape definition")).Should().Be(1);
                    txn.Commit();
                }
                connection.Close();
            } //this will cause Dispose and should cause the connection to be closed and free any handles to the database

            if (File.Exists(dbName)) File.Delete(dbName); //will fail if the file still has any handles handles
        }
        
        [Fact]
        public void Can_Import_FileBased_Geometry_Database()
        {
            
            var shapeData1 = Encoding.ASCII.GetBytes("Some shape");
            var shapeData2 = Encoding.ASCII.GetBytes("Better shape definition");
            
            var toImportDbName = $"{nameof(Can_Create_And_Close_FileBased_Geometry_Database)}-import.db";
            if (File.Exists(toImportDbName)) File.Delete(toImportDbName);
            using (var toImportDb = new GeometryDatabase("GraphDatabase"))
            {
                toImportDb.Open(toImportDbName);
                var dbVersion = toImportDb.DatabaseVersion;
                dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
                var connection = toImportDb.GetConnection();
                using (var txn = connection.BeginTransaction())
                {
                    File.Exists(toImportDbName).Should().BeTrue();
                    toImportDb.AddShape(connection, 1, 20, shapeData1).Should().Be(1);
                    toImportDb.AddShape(connection, 2, 10, shapeData2).Should().Be(1);
                    txn.Commit();
                }

                connection.Close();

                var testDbName = $"{nameof(Can_Create_And_Close_FileBased_Geometry_Database)}-test.db";
                if (File.Exists(testDbName)) File.Delete(testDbName);
                using (var db = new GeometryDatabase("GraphDatabase"))
                {
                    db.Open(testDbName);
                    db.Import(toImportDb);
                    var connectionTest = db.GetConnection();
                    db.GetShapeData(connectionTest, 1).Should().BeEquivalentTo(shapeData1);
                    db.GetShapeData(connectionTest, 2).Should().BeEquivalentTo(shapeData2);
                    connectionTest.Close();
                }
                if (File.Exists(testDbName))
                    File.Delete(testDbName);
            }
            if (File.Exists(toImportDbName))
                File.Delete(toImportDbName);
        }


        [Fact]
        public void Can_Insert_Shapes_in_batch()
        {
            var dbName = $"{nameof(Can_Insert_Shapes_in_batch)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs

            var shapesA = Enumerable.Range(0, 200).Select(i => (id: i, status: 10, data: new byte[20]));
            var shapesB = Enumerable.Range(1000, 200).Select(i => (id: i, status: 10, data: new byte[20]));
            var shapesC = Enumerable.Range(2000, 200).Select(i => (id: i, status: 10, data: new byte[20]));
            var shapesD = Enumerable.Range(3000, 200).Select(i => (id: i, status: 10, data: new byte[20]));
            using (var db = new GeometryDatabase("GeometryDatabase"))
            {
                db.Open(dbName);
                var dbVersion = db.DatabaseVersion;
                dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);

                var cnxPerShape = Stopwatch.StartNew();
                foreach (var (id, status, data) in shapesA)
                {
                    using var connection = db.GetConnection();
                    using var txn = connection.BeginTransaction();
                    db.AddShape(connection, id, status, data);
                    txn.Commit();
                    connection.Close();
                }

                cnxPerShape.Stop();

                var txnPerShape = Stopwatch.StartNew();
                using (var connection = db.GetConnection())
                {
                    foreach (var (id, status, data) in shapesB)
                    {
                        using var txn = connection.BeginTransaction();
                        db.AddShape(connection, id, status, data);
                        txn.Commit();
                    }

                    connection.Close();
                }

                txnPerShape.Stop();

                var cmdPerShape = Stopwatch.StartNew();
                using (var connection = db.GetConnection())
                {
                    using var txn = connection.BeginTransaction();
                    foreach (var (id, status, data) in shapesC)
                    {
                        db.AddShape(connection, id, status, data);
                    }

                    txn.Commit();
                    connection.Close();
                }

                cmdPerShape.Stop();

                var batch = Stopwatch.StartNew();
                using (var connection = db.GetConnection())
                {
                    using var txn = connection.BeginTransaction();
                    db.AddShapes(connection, shapesD);
                    txn.Commit();
                    connection.Close();
                }

                batch.Stop();

                output.WriteLine($"Connection per shape: {cnxPerShape.ElapsedMilliseconds}ms");
                output.WriteLine($"Transaction per shape: {txnPerShape.ElapsedMilliseconds}ms");
                output.WriteLine($"Command per shape: {cmdPerShape.ElapsedMilliseconds}ms");
                output.WriteLine($"Batch: {batch.ElapsedMilliseconds}ms");

                //only assert on differences that are large (commit-per-shape vs. single commit);
                //single-transaction timings are a few ms and too noisy when tests run in parallel
                txnPerShape.ElapsedTicks.Should().BeGreaterThan(cmdPerShape.ElapsedTicks);
                txnPerShape.ElapsedTicks.Should().BeGreaterThan(batch.ElapsedTicks);
                cnxPerShape.ElapsedTicks.Should().BeGreaterThan(cmdPerShape.ElapsedTicks);
                cnxPerShape.ElapsedTicks.Should().BeGreaterThan(batch.ElapsedTicks);
            } //this will cause Dispose and should cause the connection to be closed and free any handles to the database

            if (File.Exists(dbName)) File.Delete(dbName); //will fail if the file still has any handles handles
        }

        [Fact]
        public void Can_Get_Shape_by_id()
        {
            var dbName = $"{nameof(Can_Get_Shape_by_id)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var geomDb = new GeometryDatabase("GeometryDatabase"))
            {
                geomDb.Open(dbName); //open  a file database
                var connection = geomDb.GetConnection();
                using var txn = connection.BeginTransaction();
                var toInsert = 10;
                geomDb.AddShape(connection, 0, 10, Encoding.ASCII.GetBytes("ifc10"));
                for (int i = 1; i < toInsert + 1; i++)
                    geomDb.AddShape(connection, i, 20, Encoding.ASCII.GetBytes("ifc20"));
                geomDb.AddShape(connection, toInsert + 1, 10, Encoding.ASCII.GetBytes("ifc10"));
                var node = geomDb.GetShapeData(connection, 0);
                Encoding.ASCII.GetString(node).Should().Be("ifc10");
                node = geomDb.GetShapeData(connection, 5);
                Encoding.ASCII.GetString(node).Should().Be("ifc20");
                connection.Close();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Insert_Shape_Parts()
        {
            var dbName = $"{nameof(Can_Insert_Shape_Parts)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var geomDb = new GeometryDatabase("GeometryDatabase"))
            {
                geomDb.Open(dbName); //open  a file database
                var connection = geomDb.GetConnection();
                using var txn = connection.BeginTransaction();

                geomDb.AddShapeParts(connection, new List<(int, int, byte[])>()
                {
                    (0, 1, Encoding.ASCII.GetBytes("ext-layer")),
                    (0, 0, Encoding.ASCII.GetBytes("int-layer")),
                    (1, 1, Encoding.ASCII.GetBytes("int-layer-2")),
                    (1, 0, Encoding.ASCII.GetBytes("int-layer-2"))
                });

                var node = geomDb.GetShapePartData(connection, 0, 1);
                Encoding.ASCII.GetString(node).Should().Be("ext-layer");

                node = geomDb.GetShapePartData(connection, 0, 0);
                Encoding.ASCII.GetString(node).Should().Be("int-layer");

                // get all
                var nodes = geomDb.GetShapePartData(connection, 0);
                nodes.Count.Should().Be(2);
                nodes.Should().ContainKey(0);
                nodes.Should().ContainKey(1);

                connection.Close();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Get_Shape_Parts_by_ShapeId()
        {
            var dbName = $"{nameof(Can_Get_Shape_Parts_by_ShapeId)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var geomDb = new GeometryDatabase("GeometryDatabase"))
            {
                geomDb.Open(dbName); //open  a file database
                var connection = geomDb.GetConnection();
                using var txn = connection.BeginTransaction();

                geomDb.AddShapePart(connection, 0, 1, Encoding.ASCII.GetBytes("ext-layer"));
                geomDb.AddShapePart(connection, 0, 0, Encoding.ASCII.GetBytes("int-layer"));

                var node = geomDb.GetShapePartData(connection, 0, 1);
                Encoding.ASCII.GetString(node).Should().Be("ext-layer");

                node = geomDb.GetShapePartData(connection, 0, 0);
                Encoding.ASCII.GetString(node).Should().Be("int-layer");

                // get all
                var nodes = geomDb.GetShapePartData(connection, 0);
                nodes.Count.Should().Be(2);
                nodes.Should().ContainKey(0);
                nodes.Should().ContainKey(1);

                connection.Close();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Get_Mesh_by_id()
        {
            var dbName = $"{nameof(Can_Get_Mesh_by_id)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var geomDb = new GeometryDatabase("GeometryDatabase"))
            {
                geomDb.Open(dbName); //open  a file database
                var connection = geomDb.GetConnection();
                using var txn = connection.BeginTransaction();
                var toInsert = 10;
                geomDb.AddMesh(connection, 0, 10, Encoding.ASCII.GetBytes("ifc10"));
                for (int i = 1; i < toInsert + 1; i++)
                    geomDb.AddMesh(connection, i, 20, Encoding.ASCII.GetBytes("ifc20"));

                var results = geomDb.GetMeshData(connection, 0);
                results.Count.Should().Be(1);
                results.First().Key.Should().Be(10);
                Encoding.ASCII.GetString(results.First().Value).Should().Be("ifc10");
                results = geomDb.GetMeshData(connection, 5);

                results.Count.Should().Be(1);
                results.First().Key.Should().Be(20);
                Encoding.ASCII.GetString(results.First().Value).Should().Be("ifc20");
                connection.Close();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Get_Bounds_by_id()
        {
            var dbName = $"{nameof(Can_Get_Bounds_by_id)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var geomDb = new GeometryDatabase("GeometryDatabase"))
            {
                geomDb.Open(dbName); //open  a file database
                var connection = geomDb.GetConnection();
                using var txn = connection.BeginTransaction();
                var toInsert = 10;
                geomDb.AddBounds(connection, 0, Encoding.ASCII.GetBytes("ifc10"));
                for (int i = 1; i < toInsert + 1; i++)
                    geomDb.AddBounds(connection, i, Encoding.ASCII.GetBytes("ifc20"));

                var node = geomDb.GetBoundsData(connection, 0);
                Encoding.ASCII.GetString(node).Should().Be("ifc10");
                node = geomDb.GetBoundsData(connection, 5);
                Encoding.ASCII.GetString(node).Should().Be("ifc20");
                connection.Close();
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }
    }
#pragma warning restore CS0618 // Type or member is obsolete
}