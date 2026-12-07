using System;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xbim.Common;
using Xbim.Common.Step21;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.SQLite.Exceptions;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    [Collection("SampleHouse file")]
    public class InverseReferenceIndexTests
    {
        [Theory]
        [InlineData("wall.ifc", XbimSchemaVersion.Ifc4)]
        [InlineData("SampleHouse.ifc", XbimSchemaVersion.Ifc2X3)]
        public void Imported_index_matches_scan_and_cache(string fixture, XbimSchemaVersion schema)
        {
            using var model = new SqliteModel();
            model.Open();
            using (var input = File.OpenRead(Path.Combine("IfcFiles", fixture))) model.ImportStep21(input);
            model.SchemaVersion.Should().Be(schema);
            model.HasInverseReferenceIndex().Should().BeTrue();

            var products = model.Instances.OfType<IIfcProduct>().ToList();
            var indexed = products.SelectMany(p => p.IsDefinedBy.Select(r => (p.EntityLabel, r.EntityLabel))).ToArray();
            using (var cache = model.BeginInverseCaching())
                products.SelectMany(p => p.IsDefinedBy.Select(r => (p.EntityLabel, r.EntityLabel)))
                    .Should().BeEquivalentTo(indexed);
            model.UpsertSetting(SqliteModel.InverseIndexSetting, "0");
            products.SelectMany(p => p.IsDefinedBy.Select(r => (p.EntityLabel, r.EntityLabel)))
                .Should().BeEquivalentTo(indexed);
        }

        [Theory]
        [InlineData("wall.ifc", false)]
        [InlineData("wall.ifc", true)]
        [InlineData("SampleHouse.ifc", false)]
        [InlineData("SampleHouse.ifc", true)]
        public void Relationship_activation_depth_applies_when_building_inverse_cache_but_not_to_indexed_candidates(string fixture, bool useInverseCache)
        {
            using var model = new SqliteModel();
            model.Open();
            using (var input = File.OpenRead(Path.Combine("IfcFiles", fixture))) model.ImportStep21(input);
            model.AddActivationDepth<IIfcRelDefinesByProperties>(2);
            model.AddActivationDepth<IIfcRelDefinesByType>(2);
            model.AddActivationDepth<IIfcRelAssociatesClassification>(2);
            model.AddActivationDepth<IIfcRelAggregates>(2);
            model.GetActivationDepth<IIfcRelDefinesByProperties>().Should().Be(2);
            model.GetActivationDepth<IIfcRelDefinesByType>().Should().Be(2);
            model.GetActivationDepth<IIfcRelAssociatesClassification>().Should().Be(2);
            model.GetActivationDepth<IIfcRelAggregates>().Should().Be(2);
            using var entityCache = useInverseCache ? model.BeginEntityCaching() : null;
            using var cache = useInverseCache ? model.BeginInverseCaching() : null;
            var relation = model.Instances.OfType<IIfcProduct>()
                .SelectMany(product => product.IsDefinedBy).First();
            var definition = (IPersistEntity)relation.RelatingPropertyDefinition;
            definition.Activated.Should().Be(useInverseCache);
        }

        [Fact]
        public void Batched_inverse_candidates_preserve_shared_references_and_transaction_overlays()
        {
            using var model = new SqliteModel();
            model.Open();
            int wallLabel;
            int otherLabel;
            int propertySetLabel;
            int[] relationLabels;
            using (var transaction = model.BeginTransaction())
            {
                var wall = model.Instances.New<IfcWall>();
                var other = model.Instances.New<IfcWall>();
                var propertySet = model.Instances.New<IfcPropertySet>();
                var relations = Enumerable.Range(0, 40).Select(_ =>
                {
                    var relation = model.Instances.New<IfcRelDefinesByProperties>();
                    relation.RelatedObjects.Add(wall);
                    relation.RelatedObjects.Add(other);
                    relation.RelatingPropertyDefinition = propertySet;
                    return relation.EntityLabel;
                }).ToArray();
                wallLabel = wall.EntityLabel;
                otherLabel = other.EntityLabel;
                propertySetLabel = propertySet.EntityLabel;
                relationLabels = relations;
                transaction.Commit();
            }

            var storedWall = (IfcWall)model.Instances[wallLabel];
            using (var reader = model.GetEntityReaderHandle())
            {
                var types = reader.GetReferencedTypes(relationLabels.Take(32).ToArray());
                types.Keys.Should().BeEquivalentTo(new[] { wallLabel, otherLabel, propertySetLabel });
                types[wallLabel].Should().Be(model.Metadata.ExpressTypeId(typeof(IfcWall)));
            }
            var results = storedWall.IsDefinedBy.ToList();
            results.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
            results.Should().OnlyContain(r => r.RelatedObjects.Count == 2 &&
                ((IPersistEntity)r.RelatingPropertyDefinition).EntityLabel == propertySetLabel);
            using (var transaction = model.BeginTransaction())
            {
                var propertySet = (IfcPropertySet)model.Instances[propertySetLabel];
                propertySet.Name = "changed";
                var duringTransaction = storedWall.IsDefinedBy.ToList();
                duringTransaction.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
                duringTransaction.Should().OnlyContain(r => ReferenceEquals(r.RelatingPropertyDefinition, propertySet));
            }
            storedWall.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
            using (model.BeginTypeCaching())
                storedWall.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
            using (model.BeginEntityCaching())
                storedWall.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
            model.UpsertSetting(SqliteModel.InverseIndexSetting, "0");
            storedWall.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(relationLabels);
        }

        [Fact]
        public void Batched_inverse_activation_reports_missing_references()
        {
            var input = File.ReadAllText(Path.Combine("IfcFiles", "wall.ifc"));
            input.Should().Contain("(#29),#63);");
            input = input.Replace("(#29),#63);", "(#29),#999999999);");
            using var model = new SqliteModel();
            model.Open();
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(input));
            model.ImportStep21(stream);
            model.HasInverseReferenceIndex().Should().BeTrue();

            var wall = (IIfcWall)model.Instances[29];
            wall.IsDefinedBy.Select(r => r.EntityLabel).Should().Contain(64);
            model.Errors.OfType<ActivationError>().Should().Contain(error =>
                error.Message.Contains("Entity #999999999 doesn't exist in the DB"));
        }

        [Fact]
        public void Batched_inverse_activation_falls_back_when_reference_limit_is_exceeded()
        {
            using var model = new SqliteModel();
            model.Open();
            int parentLabel;
            int relationLabel;
            int[] childLabels;
            using (var transaction = model.BeginTransaction())
            {
                var parent = model.Instances.New<IfcWall>();
                var relation = model.Instances.New<IfcRelAggregates>();
                relation.RelatingObject = parent;
                childLabels = Enumerable.Range(0, 4100).Select(_ =>
                {
                    var child = model.Instances.New<IfcWall>();
                    relation.RelatedObjects.Add(child);
                    return child.EntityLabel;
                }).ToArray();
                parentLabel = parent.EntityLabel;
                relationLabel = relation.EntityLabel;
                transaction.Commit();
            }
            using (var reader = model.GetEntityReaderHandle())
                reader.GetReferencedTypes(new[] { relationLabel }).Should().HaveCount(4096);

            var storedParent = (IfcWall)model.Instances[parentLabel];
            var storedRelation = storedParent.IsDecomposedBy.Should().ContainSingle().Subject;
            storedRelation.RelatedObjects.Select(child => child.EntityLabel).Should().BeEquivalentTo(childLabels);
            model.Errors.Should().BeEmpty();
        }

        [Fact]
        public void References_through_different_properties_do_not_create_false_inverses()
        {
            using var model = new SqliteModel();
            model.Open();
            int parentLabel;
            int childLabel;
            int relationLabel;
            using (var transaction = model.BeginTransaction())
            {
                var parent = model.Instances.New<IfcWall>();
                var child = model.Instances.New<IfcWall>();
                var relation = model.Instances.New<IfcRelAggregates>();
                relation.RelatingObject = parent;
                relation.RelatedObjects.Add(child);
                parentLabel = parent.EntityLabel;
                childLabel = child.EntityLabel;
                relationLabel = relation.EntityLabel;
                transaction.Commit();
            }
            var storedParent = (IfcWall)model.Instances[parentLabel];
            var storedChild = (IfcWall)model.Instances[childLabel];
            storedParent.Decomposes.Should().BeEmpty();
            storedParent.IsDecomposedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(relationLabel);
            storedChild.IsDecomposedBy.Should().BeEmpty();
            storedChild.Decomposes.Should().ContainSingle().Which.EntityLabel.Should().Be(relationLabel);
        }

        [Fact]
        public async System.Threading.Tasks.Task Index_tracks_transactions_and_applies_the_predicate()
        {
            using var model = new SqliteModel();
            model.Open();
            IfcWall first;
            IfcWall second;
            IfcRelDefinesByProperties relation;
            using (var transaction = model.BeginTransaction())
            {
                first = model.Instances.New<IfcWall>();
                second = model.Instances.New<IfcWall>();
                relation = model.Instances.New<IfcRelDefinesByProperties>();
                relation.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                relation.RelatedObjects.Add(first);
                first.IsDefinedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(relation.EntityLabel);
                second.IsDefinedBy.Should().BeEmpty();
                transaction.Commit();
            }
            model.HasInverseReferenceIndex().Should().BeTrue();
            first.IsDefinedBy.Should().ContainSingle();
            model.Instances.Where<IfcRelDefinesByProperties>(r => false, "RelatedObjects", first).Should().BeEmpty();

            using (var transaction = model.BeginTransaction())
            {
                relation.RelatedObjects.Remove(first);
                relation.RelatedObjects.Add(second);
                first.IsDefinedBy.Should().BeEmpty();
                second.IsDefinedBy.Should().ContainSingle();
            }
            first.IsDefinedBy.Should().ContainSingle();
            second.IsDefinedBy.Should().BeEmpty();

            using (var transaction = model.BeginTransaction())
            {
                relation.RelatedObjects.Remove(first);
                relation.RelatedObjects.Add(second);
                transaction.Commit();
            }
            first.IsDefinedBy.Should().BeEmpty();
            second.IsDefinedBy.Should().ContainSingle();
            model.HasInverseReferenceIndex().Should().BeTrue();
            using (var image = new MemoryStream())
            {
                model.Save(image);
                image.Position = 0;
                using var reopened = new SqliteModel();
                await reopened.OpenReadOnly(image);
                var reopenedFirst = (IfcWall)reopened.Instances[first.EntityLabel];
                var reopenedSecond = (IfcWall)reopened.Instances[second.EntityLabel];
                reopenedFirst.IsDefinedBy.Should().BeEmpty();
                reopenedSecond.IsDefinedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(relation.EntityLabel);
            }

            using (var transaction = model.BeginTransaction())
            {
                model.Delete(relation);
                transaction.Commit();
            }
            second.IsDefinedBy.Should().BeEmpty();
            model.HasInverseReferenceIndex().Should().BeTrue();
        }

        [Fact]
        public async System.Threading.Tasks.Task Readonly_image_uses_index_and_legacy_database_falls_back()
        {
            using var model = new SqliteModel();
            model.Open();
            using (var input = File.OpenRead(Path.Combine("IfcFiles", "wall.ifc"))) model.ImportStep21(input);
            using var image = new MemoryStream();
            model.Save(image);
            image.Position = 0;
            using var copy = new SqliteModel();
            await copy.OpenReadOnly(image);
            copy.HasInverseReferenceIndex().Should().BeTrue();
            copy.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel)
                .Should().BeEquivalentTo(model.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel));

            var path = Path.Combine(Path.GetTempPath(), $"xbim-legacy-{Guid.NewGuid():N}.db");
            try
            {
                File.WriteAllBytes(path, image.ToArray());
                using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "DROP TRIGGER inverse_index_node_insert; DROP TRIGGER inverse_index_node_update; DROP TRIGGER inverse_index_node_delete; DROP TABLE inverse_references; DELETE FROM settings WHERE key='XbimInverseReferenceIndex';";
                    command.ExecuteNonQuery();
                }
                using (var legacy = new SqliteModel())
                {
                    legacy.Open(path, readOnly: true, pooling: false);
                    legacy.HasInverseReferenceIndex().Should().BeFalse();
                    legacy.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel)
                        .Should().BeEquivalentTo(model.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel));
                }
                using (var legacy = new SqliteModel())
                {
                    legacy.Open(path, pooling: false);
                    using (var transaction = legacy.BeginTransaction())
                    {
                        legacy.Instances.New<IfcWall>();
                        transaction.Commit();
                    }
                    legacy.HasInverseReferenceIndex().Should().BeFalse();
                    legacy.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel)
                        .Should().BeEquivalentTo(model.Instances.OfType<IIfcProduct>().SelectMany(p => p.IsDefinedBy).Select(r => r.EntityLabel));
                }
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Direct_graph_node_changes_invalidate_index()
        {
            using var model = new SqliteModel();
            model.Open();
            using (var input = File.OpenRead(Path.Combine("IfcFiles", "wall.ifc"))) model.ImportStep21(input);
            model.HasInverseReferenceIndex().Should().BeTrue();
            var wall = model.Instances.OfType<IIfcWall>().First();
            var expected = wall.IsDefinedBy.Select(r => r.EntityLabel).ToArray();
            var data = model.GetData(wall.EntityLabel);
            model.UpsertNode(wall.EntityLabel, wall.ExpressType.TypeId, data);
            model.HasInverseReferenceIndex().Should().BeFalse();
            wall.IsDefinedBy.Select(r => r.EntityLabel).Should().BeEquivalentTo(expected);
        }
    }
}
