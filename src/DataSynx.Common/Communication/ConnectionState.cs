using System;
namespace DataSynx.Common.Communication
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

