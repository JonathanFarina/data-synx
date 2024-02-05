// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 07/07/2020
//
// NotificationHub.cs
//
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;

namespace DataSynx_Server.Hubs
{
    public class NotificationHub :Hub
    {
        private readonly Notifications _notifications;

        public NotificationHub(Notifications notifications)
        {
            _notifications = notifications;
        }

        public async Task Notify(string message)
        {
            await _notifications.Notify(message);
        }
    }
}
