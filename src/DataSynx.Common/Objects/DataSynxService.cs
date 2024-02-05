using System;
using DataSynx.Common.Extensions;
using DataSynx.Common.IO;
using DataSynx.Common.Models;

namespace DataSynx.Common.Objects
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

