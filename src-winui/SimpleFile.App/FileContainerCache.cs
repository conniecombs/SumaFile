using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SimpleFile.App;

/// <summary>
/// Keep a small set of detached row containers across folder changes. ListView
/// still chooses and prepares its own containers first. Never share controls
/// between panes or override the selection and data binding of a live row.
/// </summary>
internal sealed class FileContainerCache
{
    private readonly List<Pool> _pools = [];
    internal bool Suspended { get; private set; }

    internal void Attach(ListView list) => _pools.Add(new Pool(this, list));

    internal void Trim(bool suspend)
    {
        Suspended = suspend;
        foreach (var pool in _pools) pool.Clear();
    }

#if DEBUG
    internal int Retained => _pools.Sum(pool => pool.Count);

    internal object Sample(ListView list) => _pools.Single(pool => pool.List == list).Sample();
#endif

    private sealed class Pool
    {
        // During a quick switch two sets of containers can detach before WinUI clears
        // the first set's parent and index. Make room for both without raising the limit
        // on live controls waiting for Unloaded.
        private const int DepartingLimit = 48;
        private const int AvailableLimit = 2 * DepartingLimit;
        private readonly FileContainerCache _owner;
        private readonly HashSet<ListViewItem> _available = [];
        private readonly HashSet<ListViewItem> _leaving = [];

#if DEBUG
        internal ListView List { get; }
        private int _suggestions, _reused, _misses, _clears, _overflow;
        internal object Sample() => new
        {
            suggested = _suggestions, reused = _reused, misses = _misses,
            available = _available.Count, leaving = _leaving.Count, overflow = _overflow,
            clears = _clears, suspended = _owner.Suspended,
        };
#endif

        internal Pool(FileContainerCache owner, ListView list)
        {
#if DEBUG
            List = list;
#endif
            _owner = owner;
            list.Unloaded += (_, _) => Clear();
            list.ContainerContentChanging += OnContentChanging;
            list.ChoosingItemContainer += OnChoosing;
        }

        internal int Count => _available.Count + _leaving.Count;

        internal void Clear()
        {
#if DEBUG
            _clears++;
#endif
            foreach (var item in _leaving) item.Unloaded -= OnDetached;
            _leaving.Clear();
            _available.Clear();
        }

        // On a switch between populated folders, the recycle notice often
        // precedes detachment. Wait for Unloaded in that case.
        private void OnContentChanging(ListViewBase list, ContainerContentChangingEventArgs args)
        {
            if (_owner.Suspended || args.ItemContainer is not ListViewItem item) return;
            if (!args.InRecycleQueue)
            {
                Forget(item);
                return;
            }

            // Duplicate recycle notices must not register a second callback
            // or put the same native control in both sets.
            if (_leaving.Contains(item) || _available.Contains(item)) return;
            if (item.IsLoaded)
            {
                if (_leaving.Count >= DepartingLimit)
                {
#if DEBUG
                    _overflow++;
#endif
                    return;
                }
                _leaving.Add(item);
                item.Unloaded += OnDetached;
            }
            else Offer(item);
        }

        private void OnDetached(object sender, RoutedEventArgs args)
        {
            var item = (ListViewItem)sender;
            item.Unloaded -= OnDetached;
            if (_leaving.Remove(item) && !_owner.Suspended) Offer(item);
        }

        private void Offer(ListViewItem item)
        {
            if (_available.Count < AvailableLimit) _available.Add(item);
#if DEBUG
            else _overflow++;
#endif
        }

        private void Forget(ListViewItem item)
        {
            if (_leaving.Remove(item)) item.Unloaded -= OnDetached;
            _available.Remove(item);
        }

        private void OnChoosing(ListViewBase list, ChoosingItemContainerEventArgs args)
        {
            if (args.ItemContainer is ListViewItem suggested)
            {
#if DEBUG
                _suggestions++;
#endif
                Forget(suggested);
                return;
            }

            // WinUI can report Unloaded before it clears the old parent or
            // index. Leave that item in the bounded pool for a later choice.
            ListViewItem? reuse = null;
            foreach (var old in _available)
            {
                if (old.IsLoaded || VisualTreeHelper.GetParent(old) is not null
                    || list.IndexFromContainer(old) != -1 || old.Style != list.ItemContainerStyle) continue;
                reuse = old;
                break;
            }
#if DEBUG
            if (reuse is null) _misses++;
            else _reused++;
#endif
            if (reuse is null) return;
            _available.Remove(reuse);
            args.ItemContainer = reuse;
            args.IsContainerPrepared = false;
        }
    }
}
