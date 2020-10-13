// Copyright Wckd Rzr 2020 - All Rights Reserved
// Unauthorized copying of this file, via any medium is strictly prohibited
// Proprietary and confidential
//
// Created by Jonathan Farina on 07/07/2020
//
// Notification.cs
//


using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using DataSynx_Server.Models;

namespace DataSynx_Server.Hubs
{
    public class Notifications
    {

        private readonly Subject<Notification> _subject = new Subject<Notification>();
        private readonly ConcurrentDictionary<string, Notification> _notifications = new ConcurrentDictionary<string, Notification>();

        public Notifications(IHubContext<NotificationHub> hub)
        {
            Hub = hub;

            var notifications = new List<Notification>();

        }

        private IHubContext<NotificationHub> Hub
        {
            get;
            set;
        }

        public IEnumerable<Notification> GetAllNotifications()
        {
            return _notifications.Values;
        }

        public async Task Notify(string message)
        {
            Notification n = new Notification { Message = message, messageTime = DateTime.Now };
            _notifications.TryAdd(DateTime.Now.ToString(), n);
            await BroadcastNotification(n);
        }

        private async Task BroadcastNotification(Notification notification)
        {
            await Hub.Clients.All.SendAsync(notification.Message);
        }

        private async Task SendNotification(string UserID, Notification notification)
        {
            await Hub.Clients.User(UserID).SendAsync(notification.Message);
        }
    }
}
