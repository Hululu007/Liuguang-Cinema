package tv.engine;

import android.content.SharedPreferences;
import com.google.gson.Gson;
import com.google.gson.reflect.TypeToken;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.Collection;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;

final class MemoryPreferences implements SharedPreferences {
    private static final Gson GSON = new Gson();
    private final File storageFile;
    private final Map<String, Object> values = new ConcurrentHashMap<>();

    MemoryPreferences(String name) {
        this(name, null);
    }

    MemoryPreferences(String name, File prefsDir) {
        if (prefsDir != null) {
            prefsDir.mkdirs();
            String safe = name.replaceAll("[^a-zA-Z0-9._-]", "_");
            this.storageFile = new File(prefsDir, safe + ".json");
            loadFromDisk();
        } else {
            this.storageFile = null;
        }
    }

    private void loadFromDisk() {
        if (storageFile == null || !storageFile.isFile()) return;
        try {
            String json = Files.readString(storageFile.toPath(), StandardCharsets.UTF_8);
            Map<String, Object> loaded = GSON.fromJson(json, new TypeToken<Map<String, Object>>() { }.getType());
            if (loaded != null) values.putAll(loaded);
        } catch (Exception error) {
            System.err.println("[MemoryPreferences] Ignored unreadable preference data: " + error.getClass().getSimpleName());
        }
    }

    private synchronized boolean persistToDisk() {
        if (storageFile == null) return true;
        File tmp = new File(storageFile.getParentFile(), storageFile.getName() + ".tmp");
        try {
            final String json;
            synchronized (values) {
                json = GSON.toJson(values);
            }
            Files.writeString(tmp.toPath(), json, StandardCharsets.UTF_8);
            try {
                Files.move(tmp.toPath(), storageFile.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
            } catch (AtomicMoveNotSupportedException unsupported) {
                Files.move(tmp.toPath(), storageFile.toPath(), StandardCopyOption.REPLACE_EXISTING);
            }
            return true;
        } catch (IOException error) {
            System.err.println("[MemoryPreferences] Preference flush failed: " + error.getClass().getSimpleName());
            return false;
        } finally {
            try {
                Files.deleteIfExists(tmp.toPath());
            } catch (IOException cleanupFailure) {
                System.err.println("[MemoryPreferences] Temporary preference cleanup failed: " + cleanupFailure.getClass().getSimpleName());
            }
        }
    }

    @Override public Map<String, ?> getAll() {
        synchronized (values) {
            return new HashMap<>(values);
        }
    }
    @Override public String getString(String key, String fallback) { Object value = values.get(key); return value instanceof String ? (String) value : fallback; }
    @Override public Set<String> getStringSet(String key, Set<String> fallback) {
        Object value = values.get(key);
        if (!(value instanceof Collection<?> collection)) return fallback;
        Set<String> result = new LinkedHashSet<>();
        for (Object item : collection) if (item instanceof String text) result.add(text);
        return result;
    }
    @Override public int getInt(String key, int fallback) { Object value = values.get(key); return value instanceof Number ? ((Number) value).intValue() : fallback; }
    @Override public long getLong(String key, long fallback) { Object value = values.get(key); return value instanceof Number ? ((Number) value).longValue() : fallback; }
    @Override public float getFloat(String key, float fallback) { Object value = values.get(key); return value instanceof Number ? ((Number) value).floatValue() : fallback; }
    @Override public boolean getBoolean(String key, boolean fallback) { Object value = values.get(key); return value instanceof Boolean ? (Boolean) value : fallback; }
    @Override public boolean contains(String key) { return values.containsKey(key); }
    @Override public Editor edit() { return new MemoryEditor(); }
    @Override public void registerOnSharedPreferenceChangeListener(OnSharedPreferenceChangeListener listener) { }
    @Override public void unregisterOnSharedPreferenceChangeListener(OnSharedPreferenceChangeListener listener) { }

    private final class MemoryEditor implements Editor {
        private final Map<String, Object> updates = new HashMap<>();
        private final Set<String> removals = new HashSet<>();
        private boolean clear;

        private Editor put(String key, Object value) {
            removals.remove(key);
            updates.put(key, value);
            return this;
        }
        @Override public Editor putString(String key, String value) { return value == null ? remove(key) : put(key, value); }
        @Override public Editor putStringSet(String key, Set<String> value) { return value == null ? remove(key) : put(key, new LinkedHashSet<>(value)); }
        @Override public Editor putInt(String key, int value) { return put(key, value); }
        @Override public Editor putLong(String key, long value) { return put(key, value); }
        @Override public Editor putFloat(String key, float value) { return put(key, value); }
        @Override public Editor putBoolean(String key, boolean value) { return put(key, value); }
        @Override public Editor remove(String key) { updates.remove(key); removals.add(key); return this; }
        @Override public Editor clear() { clear = true; updates.clear(); removals.clear(); return this; }
        @Override public boolean commit() { return applyChanges(); }
        @Override public void apply() { applyChanges(); }

        private boolean applyChanges() {
            synchronized (values) {
                if (clear) values.clear();
                removals.forEach(values::remove);
                values.putAll(updates);
            }
            return persistToDisk();
        }
    }
}
