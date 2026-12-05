using FluentAssertions;
using FluentAssertions.Extensions;
using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GraphDatabase = Xbim.IO.SQLite.SqliteGraphDatabase;
using Xunit;

// ReSharper disable PossibleNullReferenceException

namespace Xbim.IO.SQLite.Tests
{
    public class GraphDatabaseTests
    {
        [Fact]
        public void Can_Read_Sqlite_Database_Version()
        {
            const string cs = "Data Source=:memory:";
            const string stm = "SELECT SQLITE_VERSION()";
            using var con = new SqliteConnection(cs);
            con.Open();
            using var cmd = new SqliteCommand(stm, con);
            var versionString = cmd.ExecuteScalar().ToString();
            var version = new Version(versionString);
            version.Major.Should().BeGreaterThanOrEqualTo(3);
        }

        [Fact]
        public void Can_Open_InMemory_IfcGraph_Database()
        {
            var ifcGraphDb = new GraphDatabase("GraphDatabase");
            ifcGraphDb.Open(); //open an in memory database
            var dbVersion = ifcGraphDb.DatabaseVersion;
            dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
        }

        [Fact]
        public void Can_Open_Database_Read_Only()
        {
            using (var ifcGraphDb = new GraphDatabase("ReadonlyDatabase"))
            {
                ifcGraphDb.Open("DbFiles/readonly.db", true);
                var dbVersion = ifcGraphDb.DatabaseVersion;
                dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
                Assert.Throws<SqliteException>(() => ifcGraphDb.UpsertNode(1, 20, "ifc text"));
            }
        }

        [Fact]
        public void Can_Create_And_Close_FileBased_IfcGraph_Database()
        {
            var dbName = $"{nameof(Can_Create_And_Close_FileBased_IfcGraph_Database)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase("GraphDatabase"))
            {
                ifcGraphDb.Open(dbName); //open  a file database
                using (ifcGraphDb.BeginTransaction())
                {
                    var dbVersion = ifcGraphDb.DatabaseVersion;
                    dbVersion.Major.Should().BeGreaterThanOrEqualTo(3);
                    File.Exists(dbName).Should().BeTrue();
                    ifcGraphDb.UpsertNode(1, 20, "ifc text").Should().Be(1);
                    ifcGraphDb.UpsertNode(1).Should().Be(0); //it is already in
                    var refs = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
                    ifcGraphDb.UpsertNodes(refs).Should()
                        .Be(refs.Length - 1); //entity 1 is already in is there should be one less
                    //update a forward reference
                    ifcGraphDb.UpsertNode(3, 20, "Better ifc definition").Should().Be(1);
                }
            } //this will cause Dispose and should cause the connection to be closed and free any handles to the database

            if (File.Exists(dbName)) File.Delete(dbName); //will fail if the file still has any handles handles
        }

        [Fact]
        public void Can_Add_Arc_Node_To_IfcGraph_Database()
        {
            var dbName = $"{nameof(Can_Add_Arc_Node_To_IfcGraph_Database)}.db";
            if (File.Exists(dbName))
                File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase($"{nameof(Can_Add_Arc_Node_To_IfcGraph_Database)}"))
            {
                ifcGraphDb.Open(dbName); //open  a file database                             
                FillArcs(ifcGraphDb);
                //update a forward reference
                ifcGraphDb.GetArcsTo(1).ToList().Should().HaveCount(2);
                ifcGraphDb.GetArcsTo(2).ToList().Should().HaveCount(1);
                ifcGraphDb.Close();
            } //this will cause Dispose and should cause the connection to be closed and free any handles to the database

            if (File.Exists(dbName)) File.Delete(dbName); //will fail if the file still has any handles 
        }

        [Fact]
        public void Can_Get_Arcs_And_Node_From_IfcGraph_Database()
        {
            var dbName = $"{nameof(Can_Get_Arcs_And_Node_From_IfcGraph_Database)}.db";
            if (File.Exists(dbName))
                File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase("GraphDatabase"))
            {
                ifcGraphDb.Open(dbName); //open  a file database                             
                FillArcs(ifcGraphDb);
                //update a forward reference
                var node = ifcGraphDb.GetNodeAndArcs(1);
                node.Arcs.Count.Should().Be(2);

                ifcGraphDb.Close();
            } //this will cause Dispose and should cause the connection to be closed and free any handles to the database

            if (File.Exists(dbName)) File.Delete(dbName); //will fail if the file still has any handles 
        }

        [Fact]
        public void Can_Count_Entities()
        {
            var dbName = $"{nameof(Can_Count_Entities)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase($"{nameof(Can_Count_Entities)}"))
            {
                ifcGraphDb.Open(dbName); //open  a file database
                var toInsert = 10;
                for (int i = 0; i < toInsert; i++)
                    ifcGraphDb.UpsertNode(i, 20, "ifc");

                ifcGraphDb.Count().Should().Be(toInsert);
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Count_Entities_Of_Type()
        {
            var dbName = $"{nameof(Can_Count_Entities_Of_Type)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase("GraphDatabase"))
            {
                ifcGraphDb.Open(dbName); //open  a file database
                var toInsert = 10;
                ifcGraphDb.UpsertNode(0, 10, "ifc");
                for (int i = 1; i < toInsert + 1; i++)
                    ifcGraphDb.UpsertNode(i, 20, "ifc");
                ifcGraphDb.UpsertNode(toInsert + 1, 10, "ifc");
                ifcGraphDb.Count().Should().Be(toInsert + 2);
                ifcGraphDb.CountOf(20).Should().Be(toInsert);
                ifcGraphDb.CountOf(10).Should().Be(2);
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Add_Large_Number_of_Nodes()
        {
            var dbName = $"{nameof(Can_Add_Large_Number_of_Nodes)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase("GraphDatabase"))
            {
                ifcGraphDb.Open(dbName);
                //100 batches of a 1000 nodes added each with 5 arcs to other random nodes, 0.5 million arcs, 100,000 nodes
                this.ExecutionTimeOf(s => FillDb(ifcGraphDb, 1000, 100, 5))
                    .Should()
                    .BeLessThanOrEqualTo(7.Seconds(), "performance is critical");
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        [Fact]
        public void Can_Get_Node_by_id()
        {
            var dbName = $"{nameof(Can_Get_Node_by_id)}.db";
            if (File.Exists(dbName)) File.Delete(dbName); //clean up previous failed runs
            using (var ifcGraphDb = new GraphDatabase("GraphDatabase"))
            {
                ifcGraphDb.Open(dbName); //open  a file database
                var toInsert = 10;
                ifcGraphDb.UpsertNode(0, 10, "ifc10");
                for (int i = 1; i < toInsert + 1; i++)
                    ifcGraphDb.UpsertNode(i, 20, "ifc20");
                ifcGraphDb.UpsertNode(toInsert + 1, 10, "ifc10");
                var node = ifcGraphDb.GetNode(0);
                node.Type.Should().Be(10);
                node.DataString.Should().Be("ifc10");
                node = ifcGraphDb.GetNode(5);
                node.Type.Should().Be(20);
                node.DataString.Should().Be("ifc20");
                //check the individual column queries
                ifcGraphDb.GetType(0).Should().Be(10);
                ifcGraphDb.GetType(5).Should().Be(20);
                ifcGraphDb.GetDataString(0).Should().Be("ifc10");
                ifcGraphDb.GetDataString(5).Should().Be("ifc20");
            }

            if (File.Exists(dbName)) File.Delete(dbName);
        }

        

        #region Helpers

        private static void CleanUp(string dbName)
        {
            if (File.Exists(dbName))
                File.Delete(dbName);
        }
        
        private static void FillArcs(GraphDatabase ifcGraphDb)
        {
            ifcGraphDb.UpsertNode(1, 20, "first one").Should().Be(1);
            ifcGraphDb.UpsertNode(2, 20, "second one").Should().Be(1);
            ifcGraphDb.UpsertNode(3, 20, "third one").Should().Be(1);
            ifcGraphDb.AddArc(1, 2).Should().Be(1);
            ifcGraphDb.AddArc(1, 3).Should().Be(1);
            ifcGraphDb.AddArc(2, 3).Should().Be(1);
        }

        private static void FillDb(Func<(GraphDatabase Database, SqliteTransaction Transaction)> funcDbSetup, int batchSize, int batchCount, int arcCount = 5, int idOffset = 1)
        {
            var dbItems = funcDbSetup.Invoke();
            var database = dbItems.Database;
            using var transaction = dbItems.Transaction;
            var rand = new Random();
            for (var b = 0; b < batchCount; b++)
            {
                var batchOffset = b * batchSize;
                for (var i = batchOffset; i < batchOffset + batchSize; i++)
                {
                    var ids = Enumerable.Range(1, arcCount).Select(j => rand.Next(0, batchCount * batchSize))
                        .ToList();
                    try
                    {
                        database.UpsertNode(i * idOffset, i, $"data {i}", ids);
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(e);
                        throw;
                    }
                }
            }

            transaction.Commit();
        }
        
        private static void FillDb(GraphDatabase ifcGraphDb, int batchSize, int batchCount, int arcCount = 5)
        {
            var rand = new Random();
            for (var b = 0; b < batchCount; b++)
            {
                using (var txn = ifcGraphDb.BeginTransaction())
                {
                    var batchOffset = b * batchSize;
                    for (var i = batchOffset; i < batchOffset + batchSize; i++)
                    {
                        var ids = Enumerable.Range(1, arcCount).Select(j => rand.Next(0, batchCount * batchSize))
                            .ToList();
                        ifcGraphDb.UpsertNode(i, i, $"data {i}", ids);
                    }

                    txn.Commit();
                }
            }
        }

        #endregion
    }
}