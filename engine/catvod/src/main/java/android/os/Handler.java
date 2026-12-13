package android.os;

import java.util.Objects;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

public class Handler {
    private static final ScheduledExecutorService EXECUTOR = Executors.newScheduledThreadPool(2, runnable -> {
        Thread thread = new Thread(runnable, "android-handler");
        thread.setDaemon(true);
        return thread;
    });
    private static final ConcurrentHashMap<Runnable, Set<TrackedTask>> TASKS = new ConcurrentHashMap<>();

    public Handler() { }
    public Handler(Looper looper) { }
    public boolean post(Runnable runnable) { return postDelayed(runnable, 0); }

    public boolean postDelayed(Runnable runnable, long delayMillis) {
        Objects.requireNonNull(runnable, "runnable");
        TrackedTask task = new TrackedTask(runnable);
        TASKS.computeIfAbsent(runnable, key -> ConcurrentHashMap.newKeySet()).add(task);
        try {
            task.setFuture(EXECUTOR.schedule(task, Math.max(0, delayMillis), TimeUnit.MILLISECONDS));
            return true;
        } catch (RuntimeException rejected) {
            untrack(task);
            throw rejected;
        }
    }

    public void removeCallbacks(Runnable runnable) {
        Set<TrackedTask> tasks = TASKS.remove(runnable);
        if (tasks != null) for (TrackedTask task : tasks) task.cancel();
    }

    private static void untrack(TrackedTask task) {
        Set<TrackedTask> tasks = TASKS.get(task.runnable);
        if (tasks == null) return;
        tasks.remove(task);
        if (tasks.isEmpty()) TASKS.remove(task.runnable, tasks);
    }

    private static final class TrackedTask implements Runnable {
        private final Runnable runnable;
        private volatile ScheduledFuture<?> future;

        private TrackedTask(Runnable runnable) { this.runnable = runnable; }
        private void setFuture(ScheduledFuture<?> future) {
            this.future = future;
            if (future.isDone()) untrack(this);
        }
        private void cancel() {
            ScheduledFuture<?> scheduled = future;
            if (scheduled != null) scheduled.cancel(false);
        }
        @Override public void run() {
            try {
                runnable.run();
            } finally {
                untrack(this);
            }
        }
    }
}
