package tv.engine;

import java.io.*;
import java.nio.channels.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.*;
import java.util.HexFormat;

/** Profile-local identifier for this desktop host. No hardware, registry or foreign app identity is read. */
public final class HostInstallationIdentity {
    private static final Object CREATION_LOCK=new Object();
    private HostInstallationIdentity() { }
    public static String get(File profile,String packageName)throws IOException {
        if(profile==null||packageName==null||packageName.isBlank())return null;
        String scope;
        try{scope=HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(packageName.getBytes(StandardCharsets.UTF_8)));}
        catch(NoSuchAlgorithmException impossible){throw new AssertionError(impossible);}
        Path directory=profile.toPath().resolve("host/identities"),file=directory.resolve(scope+".id");
        synchronized(CREATION_LOCK) {
            Files.createDirectories(directory);
            try(var channel=FileChannel.open(directory.resolve(scope+".lock"),StandardOpenOption.CREATE,StandardOpenOption.WRITE)) {
                long deadline=System.nanoTime()+2_000_000_000L;FileLock held=null;
                while(held==null) {
                    try{held=channel.tryLock();}catch(OverlappingFileLockException busy){/* Retry until the bounded lock deadline. */}
                    if(held==null) {
                        if(System.nanoTime()>=deadline)throw new IOException("Host identity is in use");
                        try{Thread.sleep(10);}catch(InterruptedException interrupted){Thread.currentThread().interrupt();throw new InterruptedIOException("Host identity read was cancelled");}
                    }
                }
                try(var lock=held) {
                    if(Files.exists(file))return read(file);
                    String created=HexFormat.of().formatHex(new SecureRandom().generateSeed(8));
                    Path temporary=Files.createTempFile(directory,"instance-",".tmp");
                    try {
                        Files.writeString(temporary,created,StandardCharsets.US_ASCII);
                        try(var output=FileChannel.open(temporary,StandardOpenOption.WRITE)){output.force(true);}
                        try{Files.move(temporary,file,StandardCopyOption.ATOMIC_MOVE);}
                        catch(AtomicMoveNotSupportedException unsupported){Files.move(temporary,file);}
                    } finally{Files.deleteIfExists(temporary);}
                    return read(file);
                }
            }
        }
    }
    private static String read(Path file)throws IOException {
        byte[] bytes;try(var input=Files.newInputStream(file)){bytes=input.readNBytes(17);}
        String value=new String(bytes,StandardCharsets.US_ASCII);
        if(bytes.length!=16||!value.matches("[0-9a-fA-F]{16}"))throw new IOException("Stored host identity is invalid; it was not replaced");
        return value;
    }
}
