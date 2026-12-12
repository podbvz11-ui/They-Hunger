using System.Threading;

namespace TABMultiplayer
{
    /// <summary>
    /// Several game instances can run at the same time (parallel test runs, and later two peers on one PC).
    /// Each process claims the first free slot 1..MaxInstances through a named mutex, held until the process
    /// exits. Instance 1 uses the plain file names; others get a suffix (".i2", "_i2") for their log,
    /// savegame copy, sequence state and run folders, so they never write each other's files.
    /// </summary>
    internal static class Instance
    {
        private const int MaxInstances = 8;
        private static Mutex _mutex; // kept alive for the whole process

        public static int Id { get; private set; } = 1;

        /// <summary>"" for instance 1, ".i2" etc. otherwise (for file names).</summary>
        public static string FileSuffix => Id == 1 ? "" : ".i" + Id;

        /// <summary>"" for instance 1, "_i2" etc. otherwise (for savegame names).</summary>
        public static string SaveSuffix => Id == 1 ? "" : "_i" + Id;

        public static void Claim()
        {
            for (int i = 1; i <= MaxInstances; i++)
            {
                var m = new Mutex(false, @"Local\TheyHunger_instance_" + i, out bool createdNew);
                if (createdNew)
                {
                    _mutex = m;
                    Id = i;
                    return;
                }
                m.Dispose();
            }
            Id = MaxInstances + 1; // more instances than slots: still unique enough for file names
        }
    }
}
