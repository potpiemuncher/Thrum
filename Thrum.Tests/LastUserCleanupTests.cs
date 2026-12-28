using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class LastUserCleanupTests
    {
        [TestMethod]
        public void OwnerThatStopsWaitingDoesNotFreeWhatTheWorkerUses()
        {
            int cleaned = 0;
            LastUserCleanup resources = new LastUserCleanup(() => cleaned++);
            resources.AddUser(); // the worker

            resources.Release(); // the owner, after its bounded wait
            Assert.AreEqual(0, cleaned);

            resources.Release(); // the worker, late
            Assert.AreEqual(1, cleaned);
        }
    }
}
