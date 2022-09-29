using System;
using System.IO;
using CoreServices;
using Foundation;

namespace DataSynx
{
	public class FileOperations
	{
		string watchPath;
        FSEventStream eventStream;
        bool syncIsRunning;
        TimeSpan eventLatency;

        public bool IsSyncing
        {
            get { return syncIsRunning; }
        }

        public FileOperations()
		{
		}

        public void StartSync(string location)
        {
            watchPath = location;
            InitializeFSEventStream();
        }



        void OnWatchPathChanged(object sender, EventArgs e)
        {
            var newWatchPath = watchPath;

            if (newWatchPath != Path.DirectorySeparatorChar.ToString())
            {
                newWatchPath.TrimEnd(Path.DirectorySeparatorChar);
            }

            if (watchPath != newWatchPath)
            {
                watchPath = newWatchPath;
                InitializeFSEventStream();
            }
        }

        void InitializeFSEventStream()
        {
            if (eventStream != null)
            {
                eventStream.Events -= OnFSEventStreamEvents;
                eventStream.Dispose();
                eventStream = null;
            }

            if (Directory.Exists(watchPath))
            {
                Console.WriteLine("Creating new Watcher: latency={0}, path={1}", eventLatency, watchPath);

                syncIsRunning = false;

                eventStream = new FSEventStream(new[] { watchPath },
                    eventLatency, FSEventStreamCreateFlags.FileEvents);
                eventStream.Events += OnFSEventStreamEvents;
                eventStream.ScheduleWithRunLoop(NSRunLoop.Current);

                ToggleSync();
            }
        }

        public void ToggleSync()
        {
            if (syncIsRunning)
            {
                eventStream.Stop();
                syncIsRunning = false;
            }
            else
            {
                eventStream.Start();
                syncIsRunning = true;
            }
        }

        void OnFSEventStreamEvents(object sender, FSEventStreamEventsArgs e)
        {
            Console.WriteLine("Something Happened!");
            SyncEngine s = new SyncEngine();
            s.SyncFile(e.Events[0].Path);
        }

        private void FlushStreamAsync(NSObject sender)
        {
            if (eventStream != null)
            {
                Console.WriteLine("Flush Async: {0}", eventStream.FlushAsync());
            }
        }

        private void FlushStreamSync(NSObject sender)
        {
            eventStream.FlushSync();
        }

        private void ChangeWatchPath(NSObject sender)
        {
        }

    }
}

