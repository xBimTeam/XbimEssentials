using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Xbim.Common.Step21;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class SqliteStepStringTests
    {
        [Fact]
        public void ImportedEscapedBackslashMatchesMemoryModelAfterReopen()
        {
            var source = File.ReadAllText(Path.Combine("IfcFiles", "wall.ifc"));
            source.Should().Contain("'A Standard rectangular wall',$,$,#39");
            source = source.Replace("'A Standard rectangular wall',$,$,#39", @"'name\\',$,'next',#39");
            var bytes = Encoding.ASCII.GetBytes(source);
            var memoryProvider = new MemoryModelProvider();
            var sqliteProvider = new SqliteModelProvider();
            var path = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".xbimp");
            try
            {
                using var memoryStream = new MemoryStream(bytes);
                using var memory = memoryProvider.Open(memoryStream, StorageType.Ifc, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel);
                using (var sqliteStream = new MemoryStream(bytes))
                using (var sqlite = sqliteProvider.Open(sqliteStream, StorageType.Ifc, XbimSchemaVersion.Ifc4, XbimModelType.SqliteModel))
                    sqliteProvider.Persist(sqlite, path);
                using var reopened = (SqliteModel)sqliteProvider.Open(path, XbimSchemaVersion.Ifc4);
                var expected = memory.Instances.OfType<IfcWall>().Single();
                var actual = reopened.Instances.OfType<IfcWall>().Single();
                expected.Name.ToString().Should().Be(@"name\");
                actual.Name.ToString().Should().Be(expected.Name.ToString());
                actual.Description.Should().BeNull();
                actual.ObjectType.ToString().Should().Be("next");
                actual.ObjectPlacement.EntityLabel.Should().Be(expected.ObjectPlacement.EntityLabel);
                actual.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(expected.IsDefinedBy.Select(r => r.EntityLabel));
                reopened.Errors.Should().BeEmpty();
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }
    }
}
