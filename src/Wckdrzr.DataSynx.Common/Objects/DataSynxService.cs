using System;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.IO;
using Wckdrzr.DataSynx.Common.Models;

namespace Wckdrzr.DataSynx.Common.Objects
{
	public abstract class DataSynxService
	{
        public DeviceConfig InstanceDeviceConfig;

        public DataSynxService()
		{
            DeviceConfig config = DeviceConfiguration.ReadConfig();
            if (config == null)
            {
                string serviceName = this.GetType().Name;
                serviceName.Concat(Time.Epoc().ToString());

                InstanceDeviceConfig = DeviceConfiguration.CreateDeviceConfig(serviceName);
            }
            else
            {
                InstanceDeviceConfig = config;
            }
        } 
	}
}

