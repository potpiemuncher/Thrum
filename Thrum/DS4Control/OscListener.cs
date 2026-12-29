/*
Thrum
Copyright (C) 2026  Thrum contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using SharpOSC;

namespace DS4Windows
{
    /// <summary>
    /// Receives OSC messages. SharpOSC's own listener always binds every
    /// network interface, and OSC has no password, so any device on the
    /// network could press buttons. This one binds the PC itself unless asked
    /// otherwise, and still leaves reading the messages to SharpOSC.
    /// </summary>
    public sealed class OscListener : IDisposable
    {
        private const int SioUdpConnReset = unchecked((int)0x9800000C);

        private readonly UdpClient client;
        private readonly Action<OscPacket> received;
        private readonly Action<Exception> unreadable;
        private volatile bool closed;

        /// <param name="unreadable">
        /// Gets every error of reading or handling one message. Nothing may
        /// leave the receive thread: that would end the application.
        /// </param>
        public OscListener(int port, bool otherComputers,
            Action<OscPacket> received, Action<Exception> unreadable)
        {
            this.received = received;
            this.unreadable = unreadable;
            client = new UdpClient(new IPEndPoint(
                otherComputers ? IPAddress.Any : IPAddress.Loopback, port));

            // Otherwise a reply to a program that has closed its port makes
            // the next receive fail.
            client.Client.IOControl(SioUdpConnReset, new byte[4], null);

            new Thread(Receive)
            {
                IsBackground = true,
                Name = "OSC Server",
            }.Start();
        }

        internal IPEndPoint LocalEndPoint =>
            (IPEndPoint)client.Client.LocalEndPoint;

        public void Close()
        {
            closed = true;
            client.Close();
        }

        public void Dispose() => Close();

        private void Receive()
        {
            while (!closed)
            {
                byte[] data;
                try
                {
                    IPEndPoint sender = null;
                    data = client.Receive(ref sender);
                }
                catch (Exception e) when (e is SocketException ||
                    e is ObjectDisposedException)
                {
                    if (!closed)
                    {
                        // Do not spin if the socket keeps failing.
                        Thread.Sleep(200);
                    }

                    continue;
                }

                try
                {
                    received(OscPacket.GetPacket(data));
                }
                catch (Exception e)
                {
                    unreadable(e);
                }
            }
        }
    }
}
