"""Structural checks and a synthetic CSV parser test. Does not run the C# UI."""
from pathlib import Path
from tempfile import TemporaryDirectory
import sys
import re

root = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(root / 'tools'))
from summarize_perf import summarize

app = root / "upstream/AppGroup/AppGroup"
def read(name):
    return (app / name).read_text(encoding='utf-8-sig')

source = read("PopupWindow.xaml.cs")
policy = read("PopupPolicy.cs")
assert 'delayMs >= 0 && delayMs <= 30' in policy and '!fromClick && string.Equals(source, "HoverOpen"' in policy
assert source.count('IsFastHoverReveal =') == 1
up = source.split('private void AnimateWindowSlideUp(',1)[1].split('private static BitmapImage GetOrCreatePlaceholder()',1)[0]
down = source.split('private void AnimateWindowSlideDown(',1)[1].split('timer.Start();',1)[0]
assert '_zLock' not in source and 'Task.Run(' not in up + down
for slide in (up, down):
    assert 'DispatcherQueue.CreateTimer()' in slide and '!= _slideSeq' in slide and 'timer.Stop()' in slide
dismissal = source.split('private void WatchHoverDismissal(',1)[1].split('private static bool IsPointOnTaskbar',1)[0]
assert all(token in dismissal for token in ('seq != _openSeq','_focusTimer != null','onPopup || onAnchor',
    'ExtensionManager.IsFlyoutOpen','CloseAllPopups();','timer.Stop();'))
print('PASS dispatcher-owned window slide timers, cancellation and hover dismissal guards (source only)')
assert len(re.findall(r'\.EnableWindowSlideAnimation && !IsFastHoverReveal',source)) == 3
assert '.EnableContentSlideAnimation && !IsFastHoverReveal' in source
assert source.index('IsFastHoverReveal =') < source.index('await LoadConfiguration(trace, stripCurrent)')
assert 'await popup.PreloadLastGroupAsync(lastGroup)' in read('App.xaml.cs')
assert 'popup._groupFilter =' not in read('App.xaml.cs')
assert '_groups =' not in source.split('internal async Task PreloadLastGroupAsync',1)[1].split('private async Task WarmIconAsync',1)[0]
init = source.split('private async Task InitializeWindow(',1)[1].split('private void HideAndResetSize',1)[0]
for key in ('_currentColumns = maxColumns', '_sortMode = filteredGroup', 'CreateLabelTemplates(_labelSize)'):
    assert init.index(key) < init.index('await CreateDynamicContent(trace)')
assert init.index('await CreateDynamicContent(trace)') < init.index('trace?.MarkLayout()') < init.index('trace?.MarkShow()')
print('PASS source wiring for hover/click/close, isolated startup preload and layout selection')
assert 'if (row.Leading) firstRows.Add(pending)' in source and 'Task.WhenAny(ready' in source
assert 'PopupItems.Select(i => i.Path).ToArray()' in source and 'ReferenceEquals(sender, _gridView)' in source
assert 'result.Add(p, entry?.DeepClone())' in read('GroupOrder.cs')
assert 'File.Replace(staging, path, path + ".bak")' in read('GroupOrder.cs')
assert 'generation != _generation' in read('MemoryIconBank.cs')
assert 'MemoryIconBank.Invalidate(' in read('IconCache.cs')
assert 'thread.SetApartmentState(ApartmentState.STA)' in read('GroupModelCache.cs')
assert 'finally { Release(sc); }' in read('GroupModelCache.cs')
assert 'finally { Release(shell); }' in read('GroupModelCache.cs')
print('PASS source wiring for cancellation, reorder identity, backup, cache and COM lifetime')
header = re.search(r'const string Header = "([^"]+)"', read("PopupPerfTelemetry.cs"))[1]
with TemporaryDirectory() as tmp:
    p = Path(tmp) / 'synthetic.csv'
    def run(records):
        p.write_text(header+'\n'+'\n'.join(records),encoding='utf-8-sig')
        return summarize(p)
    rows = [f'{i},hover,1,2,2,0,0,0,0,0,0,{i}.0,0' for i in range(20,0,-1)]
    assert run(rows) == [('hover','1','warm',20,10.0,19.0,0)]
    for bad in ([], [rows[0],rows[0]], [rows[0].replace('20.0','NaN')]):
        try: run(bad)
        except ValueError: continue
        raise AssertionError(bad)
print('PASS synthetic telemetry parser (nearest rank, duplicates, empty and nonfinite). No live timings.')
