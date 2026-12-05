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
