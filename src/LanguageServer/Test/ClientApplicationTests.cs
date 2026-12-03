using System.IO;
using System.Threading.Tasks;
using Microsoft.Python.LanguageServer.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using StreamJsonRpc;

namespace Microsoft.Python.LanguageServer.Tests {
    [TestClass]
    public class ClientApplicationTests {
        [TestMethod, Priority(0)]
        public async Task NotificationsIgnoreClosedConnection() {
            var rpc = new JsonRpc(Stream.Null);
            rpc.StartListening();
            rpc.Dispose();
            var clientApp = new ClientApplication(rpc);

            await clientApp.NotifyAsync("python/endProgress");
            await clientApp.NotifyAsync("python/reportProgress", "message");
            await clientApp.NotifyWithParameterObjectAsync("window/logMessage", new object());
        }
    }
}
