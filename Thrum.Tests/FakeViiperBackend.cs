using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DS4Windows;

namespace Thrum.Tests
{
    /// <summary>
    /// Speaks just enough of the backend's protocol, on a port of its own, to
    /// run a <see cref="ViiperOutDevice"/> without a backend or a driver. It
    /// holds one device: bus 1, device 1.
    /// </summary>
    internal sealed class FakeViiperBackend : IDisposable
    {
        private readonly TcpListener listener;
        private readonly List<TcpClient> streams = new List<TcpClient>();
        private readonly object gate = new object();
        private int streamsOpened;
        private int listRequests;

        public FakeViiperBackend()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Client = new ViiperClient("127.0.0.1",
                ((IPEndPoint)listener.LocalEndpoint).Port);
            _ = AcceptLoop();
        }

        public ViiperClient Client { get; }

        /// <summary>Whether the backend still knows the device.</summary>
        public bool HasDevice { get; set; } = true;

        /// <summary>What the lifetime is told about the backend.</summary>
        public bool Replaced { get; set; }

        /// <summary>Replaces the answer to a device list request.</summary>
        public string ListAnswer { get; set; }

        public int StreamsOpened => Volatile.Read(ref streamsOpened);

        public int ListRequests => Volatile.Read(ref listRequests);

        public ViiperOutDevice StartDevice()
        {
            var device = new ViiperOutDevice(OutContType.ViiperX360,
                ViiperVirtualDeviceType.Xbox360, false, Client);
            var lifetime = new ViiperVirtualDeviceLifetime(1, "1", 1,
                (_, _) => { }, (_, _) => { }, _ => { }, () => { },
                new ViiperBackendInstance(1, null),
                _ => Replaced ? ViiperBackendMatch.Different
                    : ViiperBackendMatch.Same);
            device.StartOnStream(Client.OpenExistingDeviceStream(1, "1", 1,
                lifetime));
            Until(() => StreamsOpened == 1, "the first stream");
            return device;
        }

        public void DropStreams()
        {
            TcpClient[] open;
            lock (gate)
            {
                open = streams.ToArray();
                streams.Clear();
            }

            foreach (TcpClient stream in open)
            {
                stream.Dispose();
            }
        }

        /// <summary>The backend process ends: nothing listens any more.</summary>
        public void Dispose()
        {
            listener.Stop();
            DropStreams();
        }

        public static void Until(Func<bool> condition, string what,
            int milliseconds = 8000)
        {
            if (!SpinWait.SpinUntil(condition, milliseconds))
            {
                throw new TimeoutException("Waited in vain for " + what + ".");
            }
        }

        private async Task AcceptLoop()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException ||
                ex is SocketException || ex is InvalidOperationException)
            {
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var request = new List<byte>();
                int value;
                while ((value = stream.ReadByte()) > 0)
                {
                    request.Add((byte)value);
                }

                string path = Encoding.UTF8.GetString(request.ToArray());
                if (path == "bus/1/1" && HasDevice)
                {
                    lock (gate)
                    {
                        streams.Add(client);
                    }

                    Interlocked.Increment(ref streamsOpened);
                    // Swallow the input reports until either side closes.
                    byte[] buffer = new byte[256];
                    while (stream.Read(buffer, 0, buffer.Length) > 0)
                    {
                    }

                    return;
                }

                string answer;
                if (path == "bus/1/list")
                {
                    Interlocked.Increment(ref listRequests);
                    answer = ListAnswer ?? (HasDevice
                        ? "{\"devices\":[{\"busId\":1,\"devId\":\"1\"}]}"
                        : "{\"devices\":[]}");
                }
                else
                {
                    if (path == "bus/1/1")
                    {
                        Interlocked.Increment(ref streamsOpened);
                    }

                    answer = "{\"status\":404,\"title\":\"Not Found\"}";
                }

                byte[] bytes = Encoding.UTF8.GetBytes(answer + "\n");
                stream.Write(bytes, 0, bytes.Length);
                client.Dispose();
            }
            catch (Exception ex) when (ex is IOException ||
                ex is SocketException || ex is ObjectDisposedException ||
                ex is InvalidOperationException)
            {
                client.Dispose();
            }
        }
    }
}
