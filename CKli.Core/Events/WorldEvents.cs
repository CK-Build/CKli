using CK.Core;
using CK.PerfectEvent;
using System;

namespace CKli.Core;

/// <summary>
/// Exposes the <see cref="World.Events"/> to which <see cref="PluginBase"/> can subscribe.
/// </summary>
public sealed class WorldEvents
{
    internal readonly PerfectEventSender<RepoAddingEventArgs> _repoAddingEventSender;
    internal readonly PerfectEventSender<RepoAddedEventArgs> _repoAddedEventSender;
    internal readonly PerfectEventSender<RepoRemovingEventArgs> _repoRemovingEventSender;
    internal readonly PerfectEventSender<CreateLTSEventArgs> _createLTSEventSender;
    internal readonly PerfectEventSender<StackMergedEventArgs> _stackMergedEventSender;
    internal readonly PerfectEventSender<PushingEventArgs> _pushingEventSender;

    internal WorldEvents()
    {
        _repoAddingEventSender = new PerfectEventSender<RepoAddingEventArgs>();
        _repoAddedEventSender = new PerfectEventSender<RepoAddedEventArgs>();
        _repoRemovingEventSender = new PerfectEventSender<RepoRemovingEventArgs>();
        _createLTSEventSender = new PerfectEventSender<CreateLTSEventArgs>();
        _stackMergedEventSender = new PerfectEventSender<StackMergedEventArgs>();
        _pushingEventSender = new PerfectEventSender<PushingEventArgs>();
    }

    internal void ReleaseEvents()
    {
        PluginInfo = null;
        FixedLayout = null;
        Issue = null;
        _repoAddingEventSender.RemoveAll();
        _repoAddedEventSender.RemoveAll();
        _repoRemovingEventSender.RemoveAll();
        _createLTSEventSender.RemoveAll();
        _stackMergedEventSender.RemoveAll();
        _pushingEventSender.RemoveAll();
    }

    static bool Raise<T>( IActivityMonitor monitor, Action<T>? handler, T e ) where T : WorldEventArgs
    {
        if( handler != null )
        {
            try
            {
                handler( e );
            }
            catch( Exception ex )
            {
                monitor.Error( $"While raising '{typeof( T ).Name}' event.", ex );
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Raised when <see cref="World.FixLayout"/> has been successfully called.
    /// </summary>
    public event Action<FixedAllLayoutEventArgs>? FixedLayout;

    internal bool SafeRaiseEvent( IActivityMonitor monitor, FixedAllLayoutEventArgs e ) => Raise( monitor, FixedLayout, e );

    /// <summary>
    /// Raised when plugin information is required.
    /// </summary>
    public event Action<PluginInfoEventArgs>? PluginInfo;

    internal bool SafeRaiseEvent( IActivityMonitor monitor, PluginInfoEventArgs e ) => Raise( monitor, PluginInfo, e );

    /// <summary>
    /// Raised by "ckli issue".
    /// </summary>
    public event Action<IssueEventArgs>? Issue;

    internal bool SafeRaiseEvent( IActivityMonitor monitor, IssueEventArgs e ) => Raise( monitor, Issue, e );

    /// <summary>
    /// Raised by "ckli repo add" and "ckli repo create" commands before anything is done: a plugin
    /// can set the <see cref="RepoAddingEventArgs.DefaultBranchName"/>.
    /// </summary>
    public PerfectEvent<RepoAddingEventArgs> RepoAdding => _repoAddingEventSender.PerfectEvent;

    /// <summary>
    /// Raised by "ckli repo add" and "ckli repo create" commands.
    /// </summary>
    public PerfectEvent<RepoAddedEventArgs> RepoAdded => _repoAddedEventSender.PerfectEvent;

    /// <summary>
    /// Raised by "ckli repo remove" before anything is changed, with the loaded <see cref="RepoRemovingEventArgs.Repo"/>:
    /// a plugin can refuse the removal (<see cref="RepoRemovingEventArgs.SetFailed"/>).
    /// </summary>
    public PerfectEvent<RepoRemovingEventArgs> RepoRemoving => _repoRemovingEventSender.PerfectEvent;

    /// <summary>
    /// Raised by "ckli world lts create" command.
    /// </summary>
    public PerfectEvent<CreateLTSEventArgs> CreateLTS => _createLTSEventSender.PerfectEvent;

    /// <summary>
    /// Raised by <see cref="World.PullStackAsync(IActivityMonitor)"/> when the pull of the Stack created a merge commit:
    /// a plugin that owns a file derived from others (declared as <c>merge=union</c> in the Stack's ".gitattributes")
    /// rebuilds it.
    /// </summary>
    public PerfectEvent<StackMergedEventArgs> StackMerged => _stackMergedEventSender.PerfectEvent;

    /// <summary>
    /// Raised by "ckli push" once the repositories have been pulled, before they are pushed: a plugin names the
    /// branches that must be pushed even when they don't track a remote branch yet.
    /// </summary>
    public PerfectEvent<PushingEventArgs> Pushing => _pushingEventSender.PerfectEvent;

}
