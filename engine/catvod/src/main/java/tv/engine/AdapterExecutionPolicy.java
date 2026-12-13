package tv.engine;

import java.io.File;
import java.util.List;

/** External catalog rules may not bootstrap native helpers or operating-system commands. */
public final class AdapterExecutionPolicy {
    public static final class Blocked extends SecurityException {
        public final String operation;
        private Blocked(String operation) { super("External adapter operation blocked: " + operation); this.operation=operation; }
    }
    private static Blocked process(){return new Blocked("process");}
    public static Process exec(Runtime runtime,String command){throw process();}
    public static Process exec(Runtime runtime,String command,String[] env){throw process();}
    public static Process exec(Runtime runtime,String command,String[] env,File dir){throw process();}
    public static Process exec(Runtime runtime,String[] command){throw process();}
    public static Process exec(Runtime runtime,String[] command,String[] env){throw process();}
    public static Process exec(Runtime runtime,String[] command,String[] env,File dir){throw process();}
    public static Process start(ProcessBuilder builder){throw process();}
    public static List<Process> startPipeline(List<ProcessBuilder> builders){throw process();}
    public static void load(String path){throw new Blocked("native-library");}
    public static void loadLibrary(String name){throw new Blocked("native-library");}
    public static void load(Runtime runtime,String path){throw new Blocked("native-library");}
    public static void loadLibrary(Runtime runtime,String name){throw new Blocked("native-library");}
}
