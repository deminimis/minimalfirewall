using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MinimalFirewall.TypedObjects;

namespace MinimalFirewall
{
    // Helper Definitions 
    public readonly struct TaskResult
    {
        public bool RequiresCacheInvalidation { get; }
        public bool RequiresWildcardRefresh { get; }

        public TaskResult(bool cache, bool wildcard)
        {
            RequiresCacheInvalidation = cache;
            RequiresWildcardRefresh = wildcard;
        }

        public static TaskResult None => new(false, false);
        public static TaskResult CacheOnly => new(true, false);
        public static TaskResult WildcardOnly => new(false, true);
    }

    public interface IFirewallTaskHandler
    {
        Task<TaskResult> HandleAsync(object payload);
    }

    // The Main Service Class
    public class BackgroundFirewallTaskService : IDisposable
    {
        private volatile bool _isDisposed = false;
        private readonly BlockingCollection<FirewallTask> _taskQueue = new(256);
        private readonly Task _worker;
        private readonly CancellationTokenSource _cancellationTokenSource = new();
        private readonly CancellationToken _shutdownToken;

        // Dependencies
        private readonly FirewallActionsService _actionsService;
        private readonly UserActivityLogger _activityLogger;
        private readonly WildcardRuleService _wildcardRuleService;
        private readonly FirewallDataService _dataService;

        private readonly Dictionary<FirewallTaskType, IFirewallTaskHandler> _handlers;

        // Idle signaling: callers can await WhenIdleAsync() to know when the queue is fully drained.
        // _outstandingWork = (queued tasks) + (tasks currently being processed). Incremented in
        // EnqueueTask before Add, decremented in RunTaskLogicAsync.finally. Single atomic counter
        // avoids the race that would exist between BlockingCollection.Count and a separate
        // "processing" flag during the window between Take() returning and the handler starting.
        private const int ShutdownDrainTimeoutMs = 5000;
        private int _outstandingWork;
        private readonly object _idleLock = new();
        private readonly List<TaskCompletionSource> _idleWaiters = [];

        private readonly object _failureLock = new();
        private Exception? _lastOperationFailure;

        public event Action<int>? QueueCountChanged;
        public event Action<string>? StatusChanged;
        public event Action? WildcardRulesChanged;
        public event Action<string>? OperationFailed;

        public BackgroundFirewallTaskService(
            FirewallActionsService actionsService,
            UserActivityLogger activityLogger,
            WildcardRuleService wildcardRuleService,
            FirewallDataService dataService)
        {
            _actionsService = actionsService;
            _activityLogger = activityLogger;
            _wildcardRuleService = wildcardRuleService;
            _dataService = dataService;

            _handlers = RegisterHandlers();

            _shutdownToken = _cancellationTokenSource.Token;
            _worker = Task.Run(ProcessQueueAsync, _shutdownToken);
        }

        internal Task<bool> ApplyWildcardMatchAsync(ApplyWildcardMatchPayload payload) =>
            EnqueueAndWaitAsync(FirewallTaskType.ApplyWildcardMatch, payload, "Applying wildcard match...");

        internal Task<bool> AddWildcardRuleAsync(WildcardRule rule) =>
            EnqueueAndWaitAsync(FirewallTaskType.AddWildcardRule, rule, "Saving wildcard definition...");

        // Unlike EnqueueAndWaitAsync, throws the import's own error so the caller can show it.
        internal Task ImportRulesAsync(ImportRulesPayload payload, CancellationToken token = default) =>
            ExecuteTaskAsync(new FirewallTask(FirewallTaskType.ImportRules, payload, "Importing firewall rules..."), token);

        private async Task<bool> EnqueueAndWaitAsync(FirewallTaskType taskType, object payload, string description)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!EnqueueTask(new FirewallTask(taskType, payload, description) { Completion = completion }))
            {
                return false;
            }

            try
            {
                return await completion.Task.WaitAsync(_shutdownToken);
            }
            catch (Exception)
            {
                // Shutdown, or a failure the worker already recorded and logged.
                return false;
            }
        }

        public bool EnqueueTask(FirewallTask task)
        {
            if (!FirewallRuntime.CanQueueMutation())
            {
                if (!FirewallRuntime.IsRestartingElevated)
                    RecordOperationFailure(new UnauthorizedAccessException("Unlock Minimal Firewall, then retry the operation."));
                return false;
            }
            // IsAddingCompleted itself throws if Dispose() raced ahead; rely on catches.
            if (_isDisposed)
            {
                task.Completion?.TrySetResult(false);
                RecordOperationFailure(new ObjectDisposedException(nameof(BackgroundFirewallTaskService)));
                return false;
            }

            Interlocked.Increment(ref _outstandingWork);
            bool added = false;
            try
            {
                added = _taskQueue.TryAdd(task);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }

            if (!added)
            {
                task.Completion?.TrySetResult(false);
                Interlocked.Decrement(ref _outstandingWork);
                SignalIdleIfQuiescent();
                RecordOperationFailure(new InvalidOperationException("The firewall task queue is full or stopping. Retry the operation."));
                return false;
            }

            // Count post-Add can throw if Dispose() raced; task is genuinely queued
            // either way, so don't unwind the increment.
            try { SafeInvoke(QueueCountChanged, _taskQueue.Count); }
            catch (ObjectDisposedException) { }
            return true;
        }

        internal async Task ExecuteTaskAsync(FirewallTask task, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            task.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!EnqueueTask(task)) throw new InvalidOperationException("The firewall task could not be queued.");
            await task.Completion.Task.WaitAsync(token).ConfigureAwait(false);
        }

        private async Task ProcessQueueAsync()
        {
            try
            {
                while (!_cancellationTokenSource.IsCancellationRequested)
                {
                    FirewallTask? task = null;

                    // 1. Smart Waiting Logic:
                    // If queue is empty, we wait UP TO 1500ms for a new item.
                    // If an item arrives, TryTake returns true immediately (no lag).
                    // If 1500ms passes, it returns false, and we update status to "Ready".
                    if (SafeQueueCount() == 0)
                    {
                        if (!_taskQueue.TryTake(out task, 1500, _cancellationTokenSource.Token))
                        {
                            // Timed out => No tasks came in for 1.5s. Safe to set Ready.
                            SafeInvoke(StatusChanged, "Ready");

                            // Now block indefinitely until work actually arrives
                            task = _taskQueue.Take(_cancellationTokenSource.Token);
                        }
                    }
                    else
                    {
                        // Queue has items, grab the next one immediately
                        task = _taskQueue.Take(_cancellationTokenSource.Token);
                    }

                    // 2. Process the task
                    if (task != null)
                    {
                        await RunTaskLogicAsync(task);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown via cancellation token.
            }
            catch (ObjectDisposedException)
            {
                // Catastrophic-shutdown path: queue disposed while worker still running.
                // Must precede InvalidOperationException (it's a subclass).
            }
            catch (InvalidOperationException)
            {
                // Graceful shutdown via CompleteAdding() once queue is drained.
            }
        }

        private async Task RunTaskLogicAsync(FirewallTask task)
        {
            SafeInvoke(StatusChanged, task.Description);
            TaskResult result = TaskResult.None;
            Exception? failure = null;

            try
            {
                if (FirewallRuntime.UsesService)
                {
                    var response = await FirewallRuntime.Client!.ExecuteAsync(ServiceRequest.FromTask(task));
                    FirewallRuntime.Client.NotifyState(response.State);
                    result = new TaskResult(true, true);
                }
                else if (_handlers.TryGetValue(task.TaskType, out var handler))
                {
                    result = await handler.HandleAsync(task.Payload);
                }
                else
                {
                    throw new InvalidOperationException($"No handler registered for task type: {task.TaskType}");
                }
            }
            catch (COMException comEx)
            {
                failure = comEx;
                _activityLogger.LogException(
                    $"BackgroundTask-{task.TaskType}-COM",
                    comEx);
            }
            catch (InvalidComObjectException invComEx)
            {
                failure = invComEx;
                _activityLogger.LogException(
                    $"BackgroundTask-{task.TaskType}-InvalidCOM",
                    invComEx);
            }
            catch (Exception ex)
            {
                failure = ex;
                _activityLogger.LogException(
                    $"BackgroundTask-{task.TaskType}",
                    ex);
            }
            finally
            {
                // Read once via SafeQueueCount so a post-Dispose race doesn't skip
                // the decrement / idle signal at the bottom of this finally.
                int queueCount = SafeQueueCount();

                // A wildcard can add some concrete rules before a later rule fails.
                if (task.TaskType is FirewallTaskType.ApplyWildcardMatch or FirewallTaskType.ImportRules ||
                    (failure != null && task.TaskType is FirewallTaskType.ApplyApplicationRule or
                        FirewallTaskType.ApplyServiceRule or FirewallTaskType.ApplyUwpRule or FirewallTaskType.ProcessPendingConnection) ||
                    (result.RequiresCacheInvalidation && queueCount == 0))
                {
                    _dataService.InvalidateRuleCache();
                    _activityLogger.LogDebug("[Cache] Invalidated MFW Rules cache after rule changes.");
                }

                if (result.RequiresWildcardRefresh)
                {
                    SafeInvoke(WildcardRulesChanged);
                }

                if (failure != null && (task.TaskType != FirewallTaskType.ImportRules || task.Completion == null))
                {
                    RecordOperationFailure(failure);
                }

                SafeInvoke(QueueCountChanged, queueCount);
                Interlocked.Decrement(ref _outstandingWork);
                SignalIdleIfQuiescent();
                if (failure == null) task.Completion?.TrySetResult(true);
                else task.Completion?.TrySetException(failure);
            }
        }

        public Exception? TakeLastOperationFailure()
        {
            lock (_failureLock)
            {
                Exception? failure = _lastOperationFailure;
                _lastOperationFailure = null;
                return failure;
            }
        }

        public Task WhenIdleAsync()
        {
            if (Volatile.Read(ref _outstandingWork) == 0)
            {
                return Task.CompletedTask;
            }

            lock (_idleLock)
            {
                if (Volatile.Read(ref _outstandingWork) == 0)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _idleWaiters.Add(tcs);
                return tcs.Task;
            }
        }

        private void SignalIdleIfQuiescent()
        {
            if (Volatile.Read(ref _outstandingWork) != 0)
            {
                return;
            }

            List<TaskCompletionSource> toSignal;
            lock (_idleLock)
            {
                if (Volatile.Read(ref _outstandingWork) != 0)
                {
                    return;
                }

                if (_idleWaiters.Count == 0)
                {
                    return;
                }

                toSignal = new List<TaskCompletionSource>(_idleWaiters);
                _idleWaiters.Clear();
            }
            foreach (var tcs in toSignal)
            {
                tcs.TrySetResult();
            }
        }

        private void RecordOperationFailure(Exception exception)
        {
            lock (_failureLock)
            {
                _lastOperationFailure = exception;
            }
            SafeInvoke(OperationFailed, exception.Message);
        }

        // Helper to prevent subscriber errors (UI crashes) from killing the service
        private void SafeInvoke(Action? action)
        {
            try { action?.Invoke(); } catch { /* Ignore UI update errors */ }
        }

        private void SafeInvoke<T>(Action<T>? action, T param)
        {
            try { action?.Invoke(param); } catch { /* Ignore UI update errors */ }
        }

        private int SafeQueueCount()
        {
            try { return _taskQueue.Count; }
            catch (ObjectDisposedException) { return 0; }
        }

        // Map the TaskType enum 
        private Dictionary<FirewallTaskType, IFirewallTaskHandler> RegisterHandlers()
        {
            var map = new Dictionary<FirewallTaskType, IFirewallTaskHandler>
            {
                // Standard Rule Handlers 
                [FirewallTaskType.ApplyApplicationRule] =
                    new ActionHandler<ApplyApplicationRulePayload>(
                        p => _actionsService.ApplyApplicationRuleChange(
                            p.AppPaths,
                            p.Action,
                            p.WildcardSourcePath,
                            p.AutoAllowedPublisher),
                        TaskResult.CacheOnly),

                                [FirewallTaskType.ReplaceApplicationRules] =
                    new ActionHandler<ReplaceApplicationRulesPayload>(
                        p => _actionsService.ReplaceApplicationRules(
                            p.AppPath,
                            p.Directions,
                            p.Action),
                        TaskResult.CacheOnly),

                                [FirewallTaskType.ApplyServiceRule] =
                    new ActionHandler<ApplyServiceRulePayload>(
                p => _actionsService.ApplyServiceRuleChange(p.ServiceName, p.Action, p.AppPath), TaskResult.CacheOnly),
                [FirewallTaskType.ApplyUwpRule] = new ActionHandler<ApplyUwpRulePayload>(
                p => _actionsService.ApplyUwpRuleChange(p.UwpApps, p.Action), TaskResult.CacheOnly),
                [FirewallTaskType.CreateAdvancedRule] =
                new ActionHandler<CreateAdvancedRulePayload>(
                    p => _actionsService.CreateAdvancedRule(
                        p.ViewModel,
                        p.InterfaceTypes,
                        p.IcmpTypesAndCodes,
                        p.RequireExactRule),
                    TaskResult.CacheOnly),

                            [FirewallTaskType.EditAdvancedRule] =
                new ActionHandler<EditAdvancedRulePayload>(
                    p => _actionsService.EditAdvancedRule(
                        p.OriginalRule,
                        p.UpdatedRule),
                    TaskResult.CacheOnly),
                [FirewallTaskType.DeleteSelectedRule] =
                      new ActionHandler<DeleteSelectedRulePayload>(
                          p => _actionsService.DeleteSelectedRule(p.Rule),
                          TaskResult.CacheOnly),

                [FirewallTaskType.DeleteApplicationRules] =
                      new ActionHandler<DeleteApplicationRulesPayload>(
                          p => _actionsService.DeleteApplicationRules(
                              p.AppPaths),
                          TaskResult.CacheOnly),

                [FirewallTaskType.DeleteUwpRules] =
                      new ActionHandler<DeleteUwpRulesPayload>(
                          p => _actionsService.DeleteUwpRules(
                              p.PackageFamilyNames),
                          TaskResult.CacheOnly),

                [FirewallTaskType.DeleteAdvancedRules] =
                      new ActionHandler<DeleteRuleNamesPayload>(
                          p => _actionsService.DeleteAdvancedRules(
                              p.RuleNames),
                          TaskResult.CacheOnly),
                [FirewallTaskType.ProcessPendingConnection] = new ActionHandler<ProcessPendingConnectionPayload>(
               p => _actionsService.ProcessPendingConnection(p.PendingConnection, p.Decision, p.Duration, p.TrustPublisher), TaskResult.CacheOnly),
                [FirewallTaskType.DeleteForeignRule] = new ActionHandler<ForeignRuleChangePayload>(
                p => _actionsService.DeleteForeignRule(p.Change), TaskResult.CacheOnly),

                [FirewallTaskType.DisableForeignRule] = new ActionHandler<ForeignRuleChangePayload>(
                p => _actionsService.DisableForeignRule(p.Change), TaskResult.CacheOnly),

                [FirewallTaskType.EnableForeignRule] = new ActionHandler<ForeignRuleChangePayload>(
                p => _actionsService.EnableForeignRule(p.Change), TaskResult.CacheOnly),


                [FirewallTaskType.SetGroupEnabledState] = new ActionHandler<SetGroupEnabledStatePayload>(
               p => _actionsService.SetGroupEnabledState(p.GroupName, p.IsEnabled), TaskResult.CacheOnly),
                [FirewallTaskType.DeleteGroup] = new AsyncActionHandler<string>(
                async p => await _actionsService.DeleteGroupAsync(p), TaskResult.CacheOnly),
                [FirewallTaskType.AcceptForeignRule] = new ActionHandler<ForeignRuleChangePayload>(
                p => _actionsService.AcceptForeignRule(p.Change), TaskResult.None),
                [FirewallTaskType.AcceptAllForeignRules] = new ActionHandler<AllForeignRuleChangesPayload>(
                p => _actionsService.AcceptAllForeignRules(p.Changes), TaskResult.None),
                [FirewallTaskType.AddWildcardRule] = new ActionHandler<WildcardRule>(
                p => _wildcardRuleService.AddRule(p),
                TaskResult.WildcardOnly),
                            [FirewallTaskType.ApplyWildcardMatch] =
                new ActionHandler<ApplyWildcardMatchPayload>(
                    p => _actionsService.ApplyWildcardMatch(
                        p.AppPath,
                        p.ServiceName,
                        p.Rule),
                    TaskResult.CacheOnly),
                [FirewallTaskType.UpdateWildcardRule] = new ActionHandler<UpdateWildcardRulePayload>(
                p => _actionsService.UpdateWildcardRule(p.OldRule, p.NewRule), new TaskResult(true, true)),
                [FirewallTaskType.RemoveWildcardRule] = new ActionHandler<DeleteWildcardRulePayload>(
                p => _actionsService.RemoveWildcardRule(p.Wildcard), new TaskResult(true, true)),
                [FirewallTaskType.DeleteWildcardRules] = new ActionHandler<DeleteWildcardRulePayload>(
                p => _actionsService.DeleteRulesForWildcard(p.Wildcard), TaskResult.CacheOnly),
                [FirewallTaskType.RemoveWildcardDefinitionOnly] = new ActionHandler<DeleteWildcardRulePayload>(
                p => _actionsService.RemoveWildcardDefinitionOnly(p.Wildcard), TaskResult.WildcardOnly),
                [FirewallTaskType.DeleteallFirewallRules] = new ActionHandler<object>(
                    _ => _actionsService.DeleteallFirewallRules(), TaskResult.CacheOnly),
                [FirewallTaskType.ImportRules] = new ActionHandler<ImportRulesPayload>(
                 p => _actionsService.ImportRules(p.JsonContent, p.Replace), new TaskResult(true, true))
            };
            return map;
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;

            try
            {
                _taskQueue.CompleteAdding();
            }
            catch (ObjectDisposedException) { /* Already disposed */ }

            // Allow worker to drain remaining queued mutations so user-initiated rule
            // changes are not abandoned on app exit. Force-cancel only if drain stalls.
            bool drained;
            try
            {
                drained = _worker.Wait(ShutdownDrainTimeoutMs);
            }
            catch (AggregateException) { drained = true; }
            catch (Exception) { drained = true; }

            if (!drained)
            {
                _cancellationTokenSource.Cancel();
                try { _worker.Wait(2000); }
                catch (AggregateException) { }
                catch (Exception) { }
            }

            // Release any callers still awaiting WhenIdleAsync().
            lock (_idleLock)
            {
                foreach (var tcs in _idleWaiters)
                {
                    tcs.TrySetCanceled();
                }

                _idleWaiters.Clear();
            }

            _cancellationTokenSource.Dispose();
            _taskQueue.Dispose();
            GC.SuppressFinalize(this);
        }

        // Helper Classes
        public class ActionHandler<T> : IFirewallTaskHandler
        {
            private readonly Action<T> _action;
            private readonly TaskResult _result;

            public ActionHandler(Action<T> action, TaskResult result)
            {
                _action = action;
                _result = result;
            }

            public Task<TaskResult> HandleAsync(object payload)
            {
                // Simplified pattern matching works for both specific types and generic objects
                if (payload is T typedPayload)
                {
                    _action(typedPayload);
                    return Task.FromResult(_result);
                }

                return Task.FromResult(TaskResult.None);
            }
        }

        public class AsyncActionHandler<T> : IFirewallTaskHandler
        {
            private readonly Func<T, Task> _func;
            private readonly TaskResult _result;

            public AsyncActionHandler(Func<T, Task> func, TaskResult result)
            {
                _func = func;
                _result = result;
            }

            public async Task<TaskResult> HandleAsync(object payload)
            {
                if (payload is T typedPayload)
                {
                    await _func(typedPayload);
                    return _result;
                }
                return TaskResult.None;
            }
        }
    }
}
