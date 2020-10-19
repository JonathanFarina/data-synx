using System;
namespace DataSynx_Client.Delegates
{
    public class DSX_Files
    {
        #region Computed Properties
        public string File { get; set; } = "";
        public string SyncStatus { get; set; } = "";
        #endregion

        #region Constructors
        public DSX_Files()
        {
        }

        public DSX_Files(string file, string syncstatus)
        {
            this.File = file;
            this.SyncStatus = syncstatus;
        }
        #endregion
    }
}