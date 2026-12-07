using System;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.SQLite;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class SqliteEntityComponentsTests
    {
        [Fact]
        public void Collection_ResolvesEntitiesUsingSqliteModel()
        {
            using var model = new SqliteModel();
            model.Open();
            var typeId = model.Metadata.ExpressTypeId(typeof(IfcWall));
            model.UpsertNode(7, typeId, "($,$,$,$,$,$,$,$,$);");
            var collection = model.InstancesInternal;

            collection.TryGetEntity(7, out var entity).Should().BeTrue();

            entity.Should().BeOfType<IfcWall>();
            entity.EntityLabel.Should().Be(7);
            entity.Model.Should().BeSameAs(model);
            entity.Activated.Should().BeFalse();
        }

        [Theory]
        [InlineData(@"C.3.Ce.05\\", @"C.3.Ce.05\")]
        [InlineData(@"a\\\\", @"a\\")]
        [InlineData("O''Brien", "O'Brien")]
        [InlineData(@"A\S\'B", "A\u00a7B")]
        [InlineData(@"A\X2\00E9\X0\", "A\u00e9")]
        public void Reader_ParsesEscapedStringsWithoutConsumingFollowingParameters(string encoded, string expected)
        {
            using var model = new SqliteModel();
            model.Open();
            var typeId = model.Metadata.ExpressTypeId(typeof(IfcWall));
            model.UpsertNode(7, typeId, $"($,$,'{encoded}',$,'next',$,$,$,$);");

            var wall = (IfcWall)model.Instances[7];
            wall.Name.ToString().Should().Be(expected);
            wall.Description.Should().BeNull();
            wall.ObjectType.ToString().Should().Be("next");
            model.Errors.Should().BeEmpty();
        }

        [Fact]
        public void Reader_BoundsAndDeduplicatesBatchedReferenceTypes()
        {
            using var model = new SqliteModel();
            var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"CREATE TABLE nodes (id INTEGER PRIMARY KEY, type INTEGER, data BLOB);
                    CREATE TABLE inverse_references(to_node INTEGER NOT NULL, from_node INTEGER NOT NULL, PRIMARY KEY(to_node, from_node)) WITHOUT ROWID;
                    CREATE INDEX inverse_references_source ON inverse_references(from_node);
                    WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM seq WHERE x < 4100)
                    INSERT INTO nodes SELECT x, 42, NULL FROM seq;
                    INSERT INTO inverse_references SELECT id, 9000 FROM nodes;
                    INSERT INTO inverse_references SELECT id, 9001 FROM nodes WHERE id <= 5;";
                command.ExecuteNonQuery();
            }
            var reader = new SqliteEntityReader(connection, model.InstancesInternal, (_, _, _, _) => { });
            var small = reader.GetReferencedTypes(new[] { 9001 });
            small.Should().HaveCount(5);
            small.Values.Should().OnlyContain(type => type == 42);
            reader.GetReferencedTypes(new[] { 9000, 9001 }).Should().HaveCount(4096);
            reader.Dispose();
        }

        [Fact]
        public void Reader_QueriesNodesAndRejectsUseAfterDisposalWithoutSqliteModel()
        {
            using var model = new SqliteModel();
            var collection = model.InstancesInternal;
            var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE nodes (id INTEGER PRIMARY KEY, type INTEGER, data BLOB); INSERT INTO nodes VALUES (7, 42, X'2824293B');";
                command.ExecuteNonQuery();
            }
            var reader = new SqliteEntityReader(connection, collection, (model, label, property, message) => throw new InvalidOperationException(message));

            reader.GetType(7).Should().Be(42);
            var node = reader.GetEntityNode(7);
            node.Id.Should().Be(7);
            node.Type.Should().Be(42);
            node.Data.Should().Equal(0x28, 0x24, 0x29, 0x3b);

            reader.Dispose();
            reader.Invoking(r => r.GetType(7)).Should().Throw<ObjectDisposedException>();
        }
    }
}
