using System;
namespace Wckdrzr.DataSynx.Common.Communication
{
    /// <summary>
    /// Enum to help understand the various transitional states of a connection
    /// </summary>
    public enum ConnectionState
	{
        Opening,
        Open,
        Closed,
        Faulted
    }
}

