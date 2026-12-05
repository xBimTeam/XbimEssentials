using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xbim.IO.SQLite;
using Xbim.IO.SQLite.Exceptions;
using Xbim.Ifc4.Interfaces;
using Xbim.IO.SQLite.Step21;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    [Collection("SampleHouse file")]
    public class ScannerExtractionTests
    {
        [Fact]
        public void FileScanner_ReadsSchemaEntitiesAndReferences()
        {
            var bytes = Encoding.ASCII.GetBytes("FILE_SCHEMA(('IFC4'));ENDSEC;DATA;#1=IFCWALL('text',#2);#2=IFCPERSON($);ENDSEC;END-ISO-10303-21;");
            var scanner = new FileScanner(bytes, bytes.Length);

            scanner.Next().Should().Be(Token.Schema);
            scanner.Schema.Should().Be("IFC4");
            scanner.Next().Should().Be(Token.EndSection);
            scanner.Next().Should().Be(Token.Entity);
            scanner.Label.Should().Be(1);
            scanner.Type.Should().Be("IFCWALL");
            scanner.Next().Should().Be(Token.Identity);
            scanner.Label.Should().Be(2);
            scanner.PropertyOrder.Should().Be(2);
            scanner.Next().Should().Be(Token.EndEntity);
            scanner.Next().Should().Be(Token.Entity);
            scanner.Label.Should().Be(2);
            scanner.Next().Should().Be(Token.EndEntity);
            scanner.Next().Should().Be(Token.EndSection);
            scanner.Next().Should().Be(Token.EndIso);
            scanner.Next().Should().Be(Token.EOF);
        }

        [Fact]
        public void MissingReference_ReportsActivationErrorsOnSqliteModel()
        {
            using var model = new SqliteModel(nameof(MissingReference_ReportsActivationErrorsOnSqliteModel));
            model.Open();
            using var stream = File.Open(@"ifcFiles/SampleHouse.ifc", FileMode.Open, FileAccess.Read, FileShare.Read);
            model.ImportStep21(stream);
            var entity = model.Instances.OfType<IIfcBuilding>(false).First();
            var data = model.GetDataString(entity.EntityLabel);
            var reference = Regex.Match(data, @"#\d+");
            reference.Success.Should().BeTrue();
            const int missingLabel = 999999999;
            var modified = data.Substring(0, reference.Index) + "#" + missingLabel + data.Substring(reference.Index + reference.Length);
            model.UpsertNode(entity.EntityLabel, entity.ExpressType.TypeId, modified);

            model.Activate(entity).Should().BeTrue();

            var error = model.Errors.OfType<ActivationError>().Should().ContainSingle().Subject;
            error.Property.Should().Be(1);
            error.Message.Should().Contain($"Entity #{missingLabel} doesn't exist in the DB");
        }
    }
}
