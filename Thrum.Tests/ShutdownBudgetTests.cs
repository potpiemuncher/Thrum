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
using System.IO;
using DS4WinWPF;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4WindowsTests
{
    /// <summary>
    /// Windows ends a process that has not answered a sign-out in about five
    /// seconds. The settings were saved last, after waits of up to eight, so a
    /// slow virtual pad cost the user the session's changes.
    /// </summary>
    [TestClass]
    public class ShutdownBudgetTests
    {
        [TestMethod]
        public void SigningOutLeavesTimeToSpareBeforeWindowsEndsTheProcess()
        {
            Assert.IsTrue(
                ShutdownBudget.SessionEnd.LongestWait + TimeSpan.FromSeconds(1) <=
                    ShutdownBudget.WindowsSessionEndLimit,
                $"Sign-out can wait {ShutdownBudget.SessionEnd.LongestWait}.");
            Assert.IsFalse(ShutdownBudget.SessionEnd.StopsBackend);
        }

        [TestMethod]
        public void ClosingTheAppStillWaitsForTheBackend()
        {
            Assert.IsTrue(ShutdownBudget.AppExit.StopsBackend);
            Assert.IsTrue(ShutdownBudget.AppExit.ServiceStop >
                ShutdownBudget.SessionEnd.ServiceStop);
        }

        [TestMethod]
        public void SettingsAreSavedBeforeAnythingThatCanWait()
        {
            string body = MethodBody("private void CleanShutdown(");

            int save = body.IndexOf("SaveSettingsForShutdown();",
                StringComparison.Ordinal);
            int stop = body.IndexOf("rootHub.Stop(", StringComparison.Ordinal);
            int wait = body.IndexOf(".Wait(", StringComparison.Ordinal);

            Assert.IsTrue(save >= 0, "CleanShutdown no longer saves settings.");
            Assert.IsTrue(stop > save, "Controllers are released before the save.");
            Assert.IsTrue(wait > save, "CleanShutdown waits before the save.");
        }

        [TestMethod]
        public void SigningOutUsesTheShortBudget()
        {
            StringAssert.Contains(
                MethodBody("private void Application_SessionEnding("),
                "CleanShutdown(budget: ShutdownBudget.SessionEnd)");
        }

        private static string MethodBody(string signature)
        {
            string source = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
                "Thrum", "App.xaml.cs")).Replace("\r\n", "\n");
            int start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, signature + " was not found.");
            int end = source.IndexOf("\n        }\n", start,
                StringComparison.Ordinal);
            return source.Substring(start, end - start);
        }

        private static string FindRepositoryRoot()
        {
            DirectoryInfo directory = new(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Thrum.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException(
                "Could not locate the repository root above " +
                AppContext.BaseDirectory + ".");
        }
    }
}
