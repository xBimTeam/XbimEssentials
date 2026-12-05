using FluentAssertions;
using System.IO;
using System.Linq;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class ModelEventTests
    {
        [Fact]
        public void Model_should_raise_inverse_event()
        {
            var modelName = $"{nameof(Model_should_raise_inverse_event)}.ifc";
            using (var model = new MemoryModel(new Ifc4.EntityFactoryIfc4()))
            {
                var i = model.Instances;
                using var txn = model.BeginTransaction("Init");
                var win = i.New<IfcWindow>(w => w.Name = "Window A");
                var pset = i.New<IfcPropertySet>(ps => ps.Name = "Test");
                var r = i.New<IfcRelDefinesByProperties>(r =>
                {
                    r.RelatedObjects.Add(win);
                    r.RelatingPropertyDefinition = pset;
                });
                txn.Commit();

                using var file = File.CreateText(modelName);
                model.SaveAsStep21(file);
            }

            var dbName = $"{nameof(Model_should_raise_inverse_event)}.db";
            using var sqlModel = new SqliteModel();
            sqlModel.Open(dbName);
            using var step21 = File.OpenRead(modelName);
            sqlModel.ImportStep21(step21);

            var accessed = 0;
            sqlModel.OnInversePropertyAccessed += (label, property) => { accessed++; };

            var window = sqlModel.Instances.FirstOrDefault<IfcWindow>();
            var psets = window.IsDefinedBy.Select(r => r.RelatingPropertyDefinition).ToList();

            psets.Should().HaveCount(1);
            accessed.Should().Be(1);
        }
    }
}
