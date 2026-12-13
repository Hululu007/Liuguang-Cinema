package android.net;

import java.net.NetworkInterface;
import java.net.SocketException;

/** Read-only host link metadata. An active interface does not claim Internet reachability or Android transport type. */
public class ConnectivityManager {
    public NetworkInfo getActiveNetworkInfo() {
        try {
            var interfaces = NetworkInterface.getNetworkInterfaces();
            if (interfaces == null) return null;
            while (interfaces.hasMoreElements()) {
                var link = interfaces.nextElement();
                if (link.isUp() && !link.isLoopback() && link.getInetAddresses().hasMoreElements()) return new NetworkInfo();
            }
        } catch (SocketException unavailable) { return null; }
        return null;
    }
}
