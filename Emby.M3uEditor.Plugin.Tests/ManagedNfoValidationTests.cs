using System.Xml;
using Emby.M3uEditor.Plugin.Service;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class ManagedNfoValidationTests
    {
        [Fact]
        public void ValidateManagedNfoXml_AcceptsGeneratedNfo()
        {
            StrmSyncService.ValidateManagedNfoXml(
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><movie><title>A &amp; B</title></movie>");
        }

        [Fact]
        public void ValidateManagedNfoXml_RejectsDoctype()
        {
            const string withEntities =
                "<?xml version=\"1.0\"?><!DOCTYPE movie [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;\">]>" +
                "<movie><title>&b;</title></movie>";

            Assert.Throws<XmlException>(() => StrmSyncService.ValidateManagedNfoXml(withEntities));
        }

        [Fact]
        public void ValidateManagedNfoXml_RejectsExternalEntity()
        {
            const string external =
                "<?xml version=\"1.0\"?><!DOCTYPE movie [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><movie>&x;</movie>";

            Assert.Throws<XmlException>(() => StrmSyncService.ValidateManagedNfoXml(external));
        }

        [Fact]
        public void ValidateManagedNfoXml_RejectsMalformedXml()
        {
            Assert.Throws<XmlException>(() => StrmSyncService.ValidateManagedNfoXml("<movie>"));
        }
    }
}
