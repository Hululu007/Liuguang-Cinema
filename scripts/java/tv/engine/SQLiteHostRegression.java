package tv.engine;

import android.content.ContentValues;
import android.database.*;
import android.database.sqlite.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.*;

/** Real SQL, file format, native execution, transactions, refresh and process-boundary checks. */
public final class SQLiteHostRegression {
    private static int checks;
    private static void check(boolean value,String name) {if(!value)throw new AssertionError(name);checks++;System.out.println("PASS "+name);}
    private static long count(SQLiteDatabase db) {try(var sql=db.compileStatement("SELECT COUNT(*) FROM items")){return sql.simpleQueryForLong();}}
    private static ContentValues item(String name,long number) {var row=new ContentValues();row.put("name",name);row.put("n",number);return row;}
    private static void write(SQLiteDatabase db,String name) {db.insertOrThrow("items",null,item(name,1));}
    private static boolean rejects(Class<? extends Throwable> type,Runnable action) {
        try{action.run();return false;}catch(Throwable error){if(!type.isInstance(error))throw new AssertionError("Unexpected error type "+error.getClass().getName(),error);return true;}
    }
    public static void main(String[] args)throws Exception {
        if(args[0].equals("--read")) {
            Path database = Path.of(java.net.URI.create(args[1]));
            check(database.getFileName().toString().equals("中文 cache.sqlite"),"The child opens the original Unicode filename");
            try(var db=SQLiteDatabase.openDatabase(database.toString(),null,SQLiteDatabase.OPEN_READONLY);
                var row=db.rawQuery("SELECT n,bin FROM items WHERE name=?",new String[]{"process-persistent"})) {
                check(row.moveToFirst()&&row.getLong(0)==9007199254740993L&&Arrays.equals(row.getBlob(1),new byte[]{0,-1,1,-128}),
                        "A fresh JVM reads the committed original integer and BLOB from the SQLite file");
            }
            return;
        }
        Path output=Path.of(args[0]).toAbsolutePath();Files.createDirectories(output);Path root=Files.createTempDirectory(output,"run-");
        Path file=root.resolve("中文 cache.sqlite");
        try(var db=SQLiteDatabase.openOrCreateDatabase(file.toFile(),null)) {
            try(var version=db.rawQuery("SELECT sqlite_version()",null)) {
                check(version.moveToFirst()&&version.getString(0).equals("3.54.1"),"Queries execute in the pinned native SQLite 3.54.1 engine");
            }
            db.execSQL("CREATE TABLE items(id INTEGER PRIMARY KEY,name TEXT UNIQUE,n INTEGER,realval REAL,bin BLOB,nil TEXT,flag INTEGER)");
            check(new String(Files.readAllBytes(file),0,16,java.nio.charset.StandardCharsets.US_ASCII).equals("SQLite format 3\0"),
                    "Persistence uses the actual SQLite file format");
            long exact=9007199254740993L;var values=item("三体 O'Brien; ?",exact);values.put("realval",1.25);values.put("bin",new byte[]{0,-1,1,-128});values.putNull("nil");values.put("flag",true);
            long id=db.insertOrThrow("items",null,values);
            check(id>0&&count(db)==1,"Typed values are inserted and return the actual row identifier");
            try(var rows=db.query("items",null,"id=?",new String[]{Long.toString(id)},null,null,null)) {
                check(rows.getPosition()==-1&&rows.isBeforeFirst()&&rows.getCount()==1,"Query cursors start before their first actual row");
                check(rejects(CursorIndexOutOfBoundsException.class,()->rows.getString(0)),"Reading before cursor movement fails explicitly");
                check(rows.moveToFirst()&&rows.isFirst()&&rows.isLast(),"Cursor movement reaches the actual first and last row");
                int name=rows.getColumnIndex("items.NAME"),number=rows.getColumnIndexOrThrow("n");
                check(rows.getString(name).equals("三体 O'Brien; ?")&&rows.getLong(number)==exact,"Unicode, quotes and integers beyond double precision survive parameter binding");
                check(rows.getDouble(rows.getColumnIndexOrThrow("realval"))==1.25&&rows.getType(number)==Cursor.FIELD_TYPE_INTEGER&&rows.getInt(rows.getColumnIndex("flag"))==1,
                        "SQLite numeric types and Boolean input keep their SQL values");
                int blob=rows.getColumnIndex("bin");byte[] bytes=rows.getBlob(blob);bytes[0]=42;
                check(Arrays.equals(rows.getBlob(blob),new byte[]{0,-1,1,-128})&&rows.getType(blob)==Cursor.FIELD_TYPE_BLOB,
                        "BLOB rows retain exact binary values without exposing mutable internal buffers");
                int nil=rows.getColumnIndex("nil");check(rows.isNull(nil)&&rows.getString(nil)==null&&rows.getLong(nil)==0&&rows.getType(nil)==Cursor.FIELD_TYPE_NULL,
                        "SQL NULL is distinct from empty text and numeric zero");
                var buffer=new CharArrayBuffer(1);rows.copyStringToBuffer(name,buffer);
                check(new String(buffer.data,0,buffer.sizeCopied).equals(rows.getString(name)),"String-to-buffer reads resize to the actual field length");
                check(!rows.moveToNext()&&rows.isAfterLast()&&rows.moveToPrevious(),"End-of-result movement preserves cursor boundary semantics");
            }
            check(db.insert("items",null,values)==-1&&count(db)==1,"A failed ordinary insert reports failure without creating a row");
            check(rejects(SQLiteConstraintException.class,()->db.insertOrThrow("items",null,values)),"Throwing insertion exposes the native constraint failure");
            check(db.insertWithOnConflict("items",null,values,SQLiteDatabase.CONFLICT_IGNORE)==-1&&count(db)==1,"Ignored conflicts do not return a previous row identifier as a new insertion");
            long replacement=db.replaceOrThrow("items",null,values);check(replacement!=id&&count(db)==1,"Replace performs SQLite replacement rather than an in-memory update");
            var update=new ContentValues();update.put("name","updated");
            check(db.update("items",update,"id=?",new String[]{Long.toString(replacement)})==1,"Updates return the actual changed-row count");
            try(var injected=db.rawQuery("SELECT * FROM items WHERE name=?",new String[]{"' OR 1=1 --"})) {
                check(injected.getCount()==0&&injected.isBeforeFirst()&&injected.isAfterLast()&&!injected.moveToFirst(),"Selection arguments remain data and empty results retain cursor semantics");
            }
            try(var statement=db.compileStatement("INSERT INTO items(name,n) VALUES(?,?)")) {
                check(rejects(SQLiteBindOrColumnIndexOutOfRangeException.class,()->statement.bindLong(3,1)),"Binding beyond the parsed SQL parameter count fails");
                statement.bindString(1,"compiled");statement.bindLong(2,7);check(statement.executeInsert()>0,"Compiled SQL executes its bound values");
                statement.clearBindings();statement.bindString(1,"cleared");statement.executeInsert();
            }
            try(var row=db.rawQuery("SELECT n FROM items WHERE name=?",new String[]{"cleared"})) {check(row.moveToFirst()&&row.isNull(0),"Clearing a statement removes earlier parameter values");}
            check(rejects(SQLiteDoneException.class,()->{try(var sql=db.compileStatement("SELECT n FROM items WHERE name='absent'")){sql.simpleQueryForLong();}}),
                    "Scalar queries distinguish no row from a real zero");
            db.execSQL("INSERT INTO items(name,n) VALUES(?,?)",new Object[]{"exec-bound",8L});
            check(db.delete("items","name=?",new String[]{"exec-bound"})==1&&db.delete("items","name=?",new String[]{"absent"})==0,
                    "Bound execution and deletion use real SQL and actual affected-row counts");
            long before=count(db);db.beginTransaction();write(db,"committed");db.setTransactionSuccessful();db.endTransaction();
            check(count(db)==before+1,"An explicitly successful transaction commits");
            before=count(db);db.beginTransaction();write(db,"rolled-back");db.endTransaction();check(count(db)==before,"An unmarked transaction rolls back");
            before=count(db);db.beginTransaction();write(db,"outer-rolled-back");db.beginTransaction();write(db,"inner-rolled-back");db.endTransaction();db.setTransactionSuccessful();db.endTransaction();
            check(count(db)==before,"An unsuccessful nested transaction rolls back the entire outer transaction");
            before=count(db);db.beginTransaction();write(db,"outer-committed");db.beginTransaction();write(db,"inner-committed");db.setTransactionSuccessful();db.endTransaction();db.setTransactionSuccessful();db.endTransaction();
            check(count(db)==before+2,"Successful nested scopes commit together");
            check(rejects(IllegalStateException.class,db::endTransaction)&&rejects(IllegalStateException.class,db::setTransactionSuccessful),"Transaction ownership is checked before changing state");
            ExecutorService workers=Executors.newFixedThreadPool(4);
            try {
                db.beginTransaction();write(db,"uncommitted-reader");var started=new CountDownLatch(1);
                Future<Integer> reader=workers.submit(()->{started.countDown();try(var rows=db.rawQuery("SELECT id FROM items WHERE name=?",new String[]{"uncommitted-reader"})){return rows.getCount();}});
                boolean blocked=false;
                try {if(!started.await(2,TimeUnit.SECONDS))throw new AssertionError("Reader did not start");try{reader.get(150,TimeUnit.MILLISECONDS);}catch(TimeoutException expected){blocked=true;}}
                finally{db.endTransaction();}
                check(blocked&&reader.get(3,TimeUnit.SECONDS)==0,"Another thread cannot read an uncommitted transaction on the shared connection");
                before=count(db);var writes=new ArrayList<Future<Long>>();
                for(int i=0;i<40;i++){final int index=i;writes.add(workers.submit(()->db.insertOrThrow("items",null,item("parallel-"+index,index))));}
                var identifiers=new HashSet<Long>();for(var result:writes)identifiers.add(result.get(5,TimeUnit.SECONDS));
                check(identifiers.size()==40&&count(db)==before+40,"Concurrent writers retain each insertion's row identifier and committed data");
            } finally{workers.shutdownNow();workers.awaitTermination(3,TimeUnit.SECONDS);}
            var change=new ContentValues();change.put("n",123L);
            try(var rows=(SQLiteCursor)db.rawQuery("SELECT name,n FROM items WHERE name=?",new String[]{"updated"})) {
                rows.moveToFirst();long old=rows.getLong(1);db.update("items",change,"name=?",new String[]{"updated"});
                check(rows.getLong(1)==old,"An existing query snapshot is stable while the database changes");
                var notifications=new AtomicInteger();rows.registerDataSetObserver(new DataSetObserver(){@Override public void onChanged(){notifications.incrementAndGet();}});
                check(rows.requery()&&rows.moveToFirst()&&rows.getLong(1)==123&&notifications.get()==1,"Requery reads current SQL data and notifies observers after refresh");
                rows.setSelectionArguments(new String[]{"compiled"});check(rows.requery()&&rows.moveToFirst()&&rows.getString(0).equals("compiled"),"Changing cursor arguments affects the refreshed SQL query");
            }
            check(db.enableWriteAheadLogging()&&db.isWriteAheadLoggingEnabled(),"WAL mode is enabled in the real SQLite database");
            db.disableWriteAheadLogging();check(!db.isWriteAheadLoggingEnabled(),"WAL can be disabled after cursors release native statements");
            db.setForeignKeyConstraintsEnabled(true);db.execSQL("CREATE TABLE parents(id INTEGER PRIMARY KEY)");db.execSQL("CREATE TABLE children(parent INTEGER REFERENCES parents(id))");
            check(rejects(SQLiteConstraintException.class,()->db.execSQL("INSERT INTO children VALUES(99)")),"Foreign-key enforcement comes from SQLite rather than a fabricated success result");
            db.setVersion(7);check(db.getVersion()==7&&!db.needUpgrade(7)&&db.needUpgrade(8),"Schema version is persisted in PRAGMA user_version");
            var persisted=item("process-persistent",exact);persisted.put("bin",new byte[]{0,-1,1,-128});db.insertOrThrow("items",null,persisted);
            boolean bounded=false;try(var rows=db.rawQuery("WITH RECURSIVE seq(v) AS (VALUES(1) UNION ALL SELECT v+1 FROM seq WHERE v<100001) SELECT v FROM seq",null)){}
            catch(SQLiteException expected){bounded=expected.getMessage().contains("row limit");}
            check(bounded&&count(db)>0,"Oversized query results fail without returning partial rows or poisoning the connection");
        }
        try(var readOnly=SQLiteDatabase.openDatabase(file.toString(),null,SQLiteDatabase.OPEN_READONLY)) {
            check(readOnly.isReadOnly()&&readOnly.getVersion()==7,"Read-only opening reads the existing database and version");
            check(rejects(SQLiteReadOnlyDatabaseException.class,()->write(readOnly,"forbidden")),"Read-only connections reject actual writes");
        }
        Path missing=root.resolve("missing.sqlite");
        check(rejects(SQLiteCantOpenDatabaseException.class,()->SQLiteDatabase.openDatabase(missing.toString(),null,SQLiteDatabase.OPEN_READWRITE))&&!Files.exists(missing),
                "Opening without a create flag never silently creates a missing database");
        var lifetime=SQLiteDatabase.create(null);var retained=lifetime.rawQuery("SELECT 42",null);lifetime.close();
        check(lifetime.isOpen()&&retained.moveToFirst()&&retained.getInt(0)==42,"An active cursor retains its database until it releases the query");
        retained.close();retained.close();check(!lifetime.isOpen(),"The final retained query closes its database exactly once");
        check(rejects(IllegalStateException.class,()->lifetime.execSQL("CREATE TABLE bad(v)")),"A fully closed database cannot report successful SQL execution");
        Path java=Path.of(System.getProperty("java.home"),"bin","java.exe");
        if(!Files.exists(java))java=java.resolveSibling("java");
        // Older Windows Java launchers can lose Unicode arguments through the ANSI code page.
        var child=new ProcessBuilder(java.toString(),"-cp",System.getProperty("java.class.path"),SQLiteHostRegression.class.getName(),"--read",file.toUri().toASCIIString())
                .redirectErrorStream(true).redirectOutput(root.resolve("child-read.log").toFile()).start();
        if(!child.waitFor(20,TimeUnit.SECONDS)){child.destroyForcibly();throw new AssertionError("Persistence child timed out");}
        check(child.exitValue()==0,"A second JVM verifies persistence across the process boundary");
        System.out.println(checks+" SQLite host checks passed");
    }
}
