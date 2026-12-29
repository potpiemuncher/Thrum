using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DS4Windows;
using DS4WindowsTests;
using DS4WinWPF.DS4Control.DTOXml;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharpOSC;

namespace Thrum.Tests
{
    [TestClass]
    public class OscListenerTests
    {
        private const string Address = "/ds4windows/0/press/cross";

        [TestMethod]
        public void OnlyThisPcIsHeardUnlessAskedOtherwise()
        {
            using var closed = new OscListener(0, otherComputers: false,
                _ => { }, _ => { });
            using var open = new OscListener(0, otherComputers: true,
                _ => { }, _ => { });

            Assert.AreEqual(IPAddress.Loopback, closed.LocalEndPoint.Address);
            Assert.AreEqual(IPAddress.Any, open.LocalEndPoint.Address);
        }

        [TestMethod]
        public void MessagesArriveAndABrokenOneDoesNotStopTheNext()
        {
            var messages = new BlockingCollection<OscMessage>();
            var errors = new BlockingCollection<Exception>();
            using var listener = new OscListener(0, otherComputers: false,
                packet =>
                {
                    var message = (OscMessage)packet;
                    messages.Add(message);
                    if (message.Address.EndsWith("throw"))
                    {
                        throw new InvalidOperationException("handler");
                    }
                }, errors.Add);
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            sender.Connect(listener.LocalEndPoint);

            Send(sender, Encoding.ASCII.GetBytes("no OSC at all"));
            Assert.IsTrue(errors.TryTake(out _, 5000));

            Send(sender, new OscMessage("/throw", 1).GetBytes());
            Assert.IsTrue(messages.TryTake(out _, 5000));
            Assert.IsTrue(errors.TryTake(out Exception error, 5000));
            Assert.AreEqual("handler", error.Message);

            Send(sender, new OscMessage(Address, 1).GetBytes());
            Assert.IsTrue(messages.TryTake(out OscMessage last, 5000));
            Assert.AreEqual(Address, last.Address);
            Assert.AreEqual(1, last.Arguments.Single());
        }

        [TestMethod]
        public void ThePortIsFreeAgainAfterClose()
        {
            var listener = new OscListener(0, false, _ => { }, _ => { });
            int port = listener.LocalEndPoint.Port;
            listener.Close();
            listener.Close();

            using var second = new OscListener(port, false, _ => { }, _ => { });
            Assert.AreEqual(port, second.LocalEndPoint.Port);
        }

        [TestMethod]
        public void OldSettingsStayClosedAndAreToldOnce()
        {
            var store = new BackingStore();
            AppSettingsRoundTrip.Read(
                "<Profile><UseOSCServer>True</UseOSCServer></Profile>")
                .MapTo(store);
            Assert.IsNull(store.oscServOpenToNetwork);

            // Not written before the user was told, or nobody would be told.
            Assert.IsNull(SaveAndLoad(store).oscServOpenToNetwork);

            bool? previous = Global.store.oscServOpenToNetwork;
            try
            {
                Global.store.oscServOpenToNetwork = store.oscServOpenToNetwork;
                Assert.IsFalse(Global.isOSCServerOpenToNetwork());
                Assert.IsTrue(Global.TakeOSCServerNetworkNotice());
                Assert.IsFalse(Global.TakeOSCServerNetworkNotice());
                store.oscServOpenToNetwork = Global.store.oscServOpenToNetwork;
            }
            finally
            {
                Global.store.oscServOpenToNetwork = previous;
            }

            Assert.AreEqual(false, SaveAndLoad(store).oscServOpenToNetwork);
        }

        [TestMethod]
        public void TheChoiceIsKept()
        {
            var store = new BackingStore { oscServOpenToNetwork = true };
            Assert.AreEqual(true, SaveAndLoad(store).oscServOpenToNetwork);
        }

        private static BackingStore SaveAndLoad(BackingStore store)
        {
            var dto = new AppSettingsDTO();
            dto.MapFrom(store);
            var loaded = new BackingStore();
            AppSettingsRoundTrip.Write(dto).MapTo(loaded);
            return loaded;
        }

        private static void Send(UdpClient client, byte[] data) =>
            client.Send(data, data.Length);
    }
}
