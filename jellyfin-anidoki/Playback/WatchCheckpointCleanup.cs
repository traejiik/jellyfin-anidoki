using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;

namespace jellyfin_anidoki.Playback;

/// <summary>Forgets the stored watches of an item that leaves the library and of a user who is deleted (D12).</summary>
public sealed class WatchCheckpointCleanup(ILibraryManager library, WatchTracker watches) : IHostedService, IEventConsumer<UserDeletedEventArgs> {
    public Task StartAsync(CancellationToken cancellationToken) {
        library.ItemRemoved += ItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        library.ItemRemoved -= ItemRemoved;
        return Task.CompletedTask;
    }

    public Task OnEvent(UserDeletedEventArgs eventArgs) {
        watches.ForgetUser(eventArgs.Argument.Id);
        return Task.CompletedTask;
    }

    private void ItemRemoved(object? sender, ItemChangeEventArgs e) {
        if (e.Item is Video video)
            watches.ForgetItem(video.Id);
    }
}
