package android.net;

/** Snapshot of an observed, up desktop network interface; no fabricated Wi-Fi or cellular identity. */
public final class NetworkInfo {
    NetworkInfo() { }
    public boolean isConnected() { return true; }
    public boolean isAvailable() { return true; }
    public boolean isConnectedOrConnecting() { return true; }
    public int getType() { return -1; }
    public int getSubtype() { return 0; }
    public String getTypeName() { return "DESKTOP"; }
    public String getSubtypeName() { return ""; }
}
