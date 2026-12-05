using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xbim.Common;
using Xbim.Ifc4.SharedBldgElements;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class SqliteDisposalTests
    {
        [Fact]
        public void Dispose_RollsBackActiveModelTransactionAndReleasesCaches()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                var model = new SqliteModel();
                model.Open(path, pooling: false);
                int label;
                using (var transaction = model.BeginTransaction())
                {
                    var wall = model.Instances.New<IfcWall>();
                    wall.Name = "committed";
                    label = wall.EntityLabel;
                    transaction.Commit();
                }

                var entityCache = model.BeginEntityCaching();
                var wallToModify = (IfcWall)model.Instances[label];
                entityCache.Size.Should().BeGreaterThan(0);
                var typeCache = model.BeginTypeCaching();
                var reader = model.GetEntityReaderHandle();
                var openTransaction = model.BeginTransaction();
                wallToModify.Name = "uncommitted";
                model.Delete(wallToModify);
                model.InstancesInternal.DelCache.Should().NotBeEmpty();

                model.Dispose();

                model.IsOpen.Should().BeFalse();
                model.CurrentTransaction.Should().BeNull();
                model.EntityCache.Should().BeNull();
                model.EntityTypeCache.Should().BeNull();
                model.InstancesInternal.ModCache.Should().BeEmpty();
                model.InstancesInternal.DelCache.Should().BeEmpty();
                entityCache.Size.Should().Be(0);
                wallToModify.Name.ToString().Should().Be("committed");
                reader.Invoking(r => r.GetAllTypes()).Should().Throw<ObjectDisposedException>();
                reader.Dispose();
                openTransaction.Dispose();
                typeCache.Dispose();
                model.Dispose();

                using var reopened = new SqliteModel();
                reopened.Open(path, readOnly: true, pooling: false);
                reopened.Instances.OfType<IfcWall>(true).Single().Name.ToString().Should().Be("committed");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Dispose_ReleasesInverseCacheAndGeometryStore()
        {
            var model = new SqliteModel();
            model.Open();
            var inverse = model.BeginInverseCaching();
            var entityCache = model.BeginEntityCaching();
            var types = model.BeginTypeCaching();
            var geometry = model.GeometryStore;
            model.Dispose();

            inverse.IsDisposed.Should().BeTrue();
            model.InverseCache.Should().BeNull();
            model.EntityCache.Should().BeNull();
            model.EntityTypeCache.Should().BeNull();
            Action useGeometry = () => geometry.BeginRead();
            useGeometry.Should().Throw<ObjectDisposedException>();
            inverse.Dispose();
            entityCache.Dispose();
            types.Dispose();
            model.Dispose();
        }

        [Fact]
        public void Dispose_BeforeOpenAndAfterCloseIsSafe()
        {
            var unopened = new SqliteModel();
            unopened.Dispose();
            unopened.Dispose();
            var closed = new SqliteModel();
            closed.Open();
            closed.Close();
            closed.Dispose();
            closed.Dispose();
        }

        [Fact]
        public void Dispose_GraphTransactionRollsBackAndCanBeDisposedAfterDatabase()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                var database = new SqliteGraphDatabase("dispose test");
                database.Open(path, pooling: false);
                var transaction = database.BeginTransaction();
                database.UpsertSetting("pending", "value");
                database.Dispose();
                database.CurrentTransaction.Should().BeNull();
                database.IsOpen.Should().BeFalse();
                transaction.Dispose();
                database.Dispose();

                using var reopened = new SqliteGraphDatabase("verification");
                reopened.Open(path, readOnly: true, pooling: false);
                reopened.GetSetting("pending").Should().BeNull();
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Close_RollsBackGraphTransactionAndAllowsReopen()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using var database = new SqliteGraphDatabase("close test");
                database.Open(path, pooling: false);
                var oldTransaction = database.BeginTransaction();
                database.UpsertSetting("pending", "value");
                database.Close();
                database.CurrentTransaction.Should().BeNull();
                database.Open(path, pooling: false);
                database.GetSetting("pending").Should().BeNull();

                using var newTransaction = database.BeginTransaction();
                oldTransaction.Dispose();
                database.CurrentTransaction.Should().NotBeNull();
                database.UpsertSetting("committed", "value");
                newTransaction.Commit();
                database.GetSetting("committed").Should().Be("value");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Dispose_DeletesTemporaryDatabaseAfterClose()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                var database = new SqliteGraphDatabase("temporary test");
                database.OpenTemporary(path);
                File.Exists(path).Should().BeTrue();
                database.Close();
                File.Exists(path).Should().BeTrue();
                database.Dispose();
                File.Exists(path).Should().BeFalse();
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }
    }
}
