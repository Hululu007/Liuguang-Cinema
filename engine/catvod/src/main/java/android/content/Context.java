package android.content;

import java.io.File;

public class Context {
    public static final String CLIPBOARD_SERVICE = "clipboard";
    public static final String WIFI_SERVICE = "wifi";
    public static final String CONNECTIVITY_SERVICE = "connectivity";
    public static final String WINDOW_SERVICE = "window";
    public static final int MODE_PRIVATE = 0;

    public Context getApplicationContext() { return this; }
    public String getPackageName() { return "tv.desktop"; }
    public android.content.pm.ApplicationInfo getApplicationInfo() {
        var info = new android.content.pm.ApplicationInfo();
        info.packageName = getPackageName();
        info.name = getClass().getName();
        info.targetSdkVersion = android.os.Build.VERSION.SDK_INT;
        info.dataDir = getFilesDir().getAbsolutePath();
        return info;
    }
    public File getFilesDir() {
        String configured = System.getProperty("tv.spider.dataDir");
        if (configured == null || configured.isBlank()) configured = System.getenv("TV_SPIDER_DATA_DIR");
        File dir = (configured != null && !configured.isBlank())
            ? new File(configured)
            : new File(System.getProperty("user.home"), "AppData/Local/TV/spider");
        dir.mkdirs();
        return dir;
    }
    public File getCacheDir() { File dir = new File(getFilesDir(), "cache"); dir.mkdirs(); return dir; }
    public File getExternalCacheDir() { return getCacheDir(); }
    public File getExternalFilesDir(String type) {
        File dir = (type == null || type.isBlank()) ? getFilesDir() : new File(getFilesDir(), safeChildName(type));
        dir.mkdirs();
        return dir;
    }
    public File getDir(String name, int mode) {
        File dir = new File(getFilesDir(), "app_" + safeChildName(name));
        dir.mkdirs();
        return dir;
    }
    public File getDatabasePath(String name) {
        File dir = new File(getFilesDir(), "databases");
        dir.mkdirs();
        return new File(dir, safeChildName(name));
    }
    private static String safeChildName(String name) {
        if (name == null || name.isBlank() || name.equals(".") || name.contains("..") || name.indexOf('/') >= 0 ||
                name.indexOf('\\') >= 0 || name.indexOf(':') >= 0 || name.indexOf('\0') >= 0) {
            throw new IllegalArgumentException("Android child paths must be simple relative names");
        }
        return name;
    }
    public android.database.sqlite.SQLiteDatabase openOrCreateDatabase(String name,int mode,android.database.sqlite.SQLiteDatabase.CursorFactory factory) {
        return android.database.sqlite.SQLiteDatabase.openOrCreateDatabase(getDatabasePath(name),factory);
    }
    public SharedPreferences getSharedPreferences(String name, int mode) { return null; }
    public Object getSystemService(String name) {
        if (WINDOW_SERVICE.equals(name)) return (android.view.WindowManager) android.view.Display::new;
        if (CONNECTIVITY_SERVICE.equals(name)) return new android.net.ConnectivityManager();
        return null;
    }
    public void startActivity(Intent intent) { }
    public android.content.res.Resources getResources() { return new android.content.res.Resources(); }
    public android.content.res.AssetManager getAssets() { return new android.content.res.AssetManager(); }
    public android.content.pm.PackageManager getPackageManager() { return new android.content.pm.PackageManager(); }
    public ContentResolver getContentResolver() { return new ContentResolver(this); }
    public int checkSelfPermission(String permission) { return android.content.pm.PackageManager.PERMISSION_GRANTED; }
    public int checkCallingOrSelfPermission(String permission) { return checkSelfPermission(permission); }
}
