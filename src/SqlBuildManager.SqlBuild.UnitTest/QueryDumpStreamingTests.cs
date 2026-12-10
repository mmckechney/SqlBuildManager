using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlBuildManager.SqlBuild.AdHocQuery;
using System;
using System.IO;
using System.Text;

namespace SqlBuildManager.SqlBuild.UnitTest
{
    [TestClass]
    public class QueryDumpStreamingTests
    {
        [TestMethod]
        public void AppendCsvDumpFiles_PreservesTextAndRemovesInputs()
        {
            string destination = Path.GetTempFileName();
            string first = Path.GetTempFileName();
            string second = Path.GetTempFileName();
            try
            {
                string payload = new string('x', 8191) + "\u00e9\r\nlast";
                File.WriteAllText(destination, "header\r\n");
                File.WriteAllText(first, payload, Encoding.Unicode);
                File.WriteAllText(second, "\nnext", new UTF8Encoding(true));
                QueryCollectionRunner.AppendCsvDumpFiles(destination, new[] { first, second });
                Assert.AreEqual("header\r\n" + payload + "\nnext", File.ReadAllText(destination));
                Assert.IsFalse(File.Exists(first));
                Assert.IsFalse(File.Exists(second));
            }
            finally
            {
                File.Delete(destination);
                File.Delete(first);
                File.Delete(second);
            }
        }
    }
}
