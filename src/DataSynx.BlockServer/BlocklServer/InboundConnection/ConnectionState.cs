using System;
namespace DataSynx.BlockServer.InboundConnection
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

