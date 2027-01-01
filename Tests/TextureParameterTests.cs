using System.Globalization;
using Xbim.Common.Step21;
using Xbim.Ifc;
using Xbim.Ifc4.Interfaces;
using Xbim.IO;
using Xunit;

namespace Xbim.Essentials.Tests
{
    public class TextureParameterTests
    {
        [Theory]
        [InlineData("en-US")]
        [InlineData("de-DE")]
        [InlineData("ar-SA")]
        public void Reads_numeric_labels_as_invariant_reals(string culture)
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                using var model = IfcStore.Create(XbimSchemaVersion.Ifc2X3, XbimStoreType.InMemoryModel);
                using var transaction = model.BeginTransaction("Texture parameters");
                var texture = model.Instances.New<Xbim.Ifc2x3.PresentationDefinitionResource.IfcTextureCoordinateGenerator>();
                texture.Parameter.Add(new Xbim.Ifc2x3.MeasureResource.IfcLabel("0.5"));

                var parameters = ((IIfcTextureCoordinateGenerator)texture).Parameter;
                Assert.Equal(0.5, (double)Assert.Single(parameters));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
