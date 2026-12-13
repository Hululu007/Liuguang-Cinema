package com.github.catvod.net;

import java.io.IOException;
import java.net.InetAddress;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.KeyStore;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;

import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.TrustManagerFactory;
import javax.net.ssl.X509TrustManager;

/**
 * Desktop-compatible socket factory that retains the JVM's certificate and hostname verification.
 * It never installs process-wide TLS defaults and does not create probe sockets.
 */
public class SSLCompat extends SSLSocketFactory {
    private final SSLSocketFactory factory = (SSLSocketFactory) SSLSocketFactory.getDefault();

    /** Kept for source compatibility with spiders; this is the platform trust manager, not a trust-all manager. */
    public static final X509TrustManager TM = platformTrustManager();

    private static X509TrustManager platformTrustManager() {
        try {
            TrustManagerFactory managers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
            managers.init((KeyStore) null);
            for (TrustManager manager : managers.getTrustManagers()) {
                if (manager instanceof X509TrustManager x509) return new DelegatingTrustManager(x509);
            }
            throw new GeneralSecurityException("No platform X509 trust manager");
        } catch (GeneralSecurityException failure) {
            throw new ExceptionInInitializerError(failure);
        }
    }

    @Override public String[] getDefaultCipherSuites() { return factory.getDefaultCipherSuites(); }
    @Override public String[] getSupportedCipherSuites() { return factory.getSupportedCipherSuites(); }
    @Override public Socket createSocket(Socket socket, String host, int port, boolean autoClose) throws IOException {
        return factory.createSocket(socket, host, port, autoClose);
    }
    @Override public Socket createSocket(String host, int port) throws IOException { return factory.createSocket(host, port); }
    @Override public Socket createSocket(String host, int port, InetAddress localHost, int localPort) throws IOException {
        return factory.createSocket(host, port, localHost, localPort);
    }
    @Override public Socket createSocket(InetAddress host, int port) throws IOException { return factory.createSocket(host, port); }
    @Override public Socket createSocket(InetAddress address, int port, InetAddress localAddress, int localPort) throws IOException {
        return factory.createSocket(address, port, localAddress, localPort);
    }

    private static final class DelegatingTrustManager implements X509TrustManager {
        private final X509TrustManager delegate;
        private DelegatingTrustManager(X509TrustManager delegate) { this.delegate = delegate; }
        @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
            delegate.checkClientTrusted(chain, authType);
        }
        @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
            delegate.checkServerTrusted(chain, authType);
        }
        @Override public X509Certificate[] getAcceptedIssuers() { return delegate.getAcceptedIssuers(); }
    }
}
