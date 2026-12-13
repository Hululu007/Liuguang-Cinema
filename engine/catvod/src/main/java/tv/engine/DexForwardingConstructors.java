package tv.engine;

import com.googlecode.d2j.*;
import com.googlecode.d2j.node.*;
import com.googlecode.d2j.node.insn.*;
import com.googlecode.d2j.reader.*;
import com.googlecode.d2j.visitors.*;
import java.io.InputStream;
import java.util.*;
import org.objectweb.asm.*;

/** Preserves the allocated DEX type before dex2jar folds ancestor constructor calls into NEW. */
final class DexForwardingConstructors {
    private record Key(String owner, String descriptor) { }
    private record Bridge(String parent, String target, String[] parameters, int access) { }
    private static final class Info {
        final String parent; final int access;
        final Map<String,Integer> constructors = new HashMap<>();
        final Set<String> forwarding = new HashSet<>();
        Info(String parent,int access) { this.parent=parent;this.access=access; }
    }
    private record Allocation(String type, Object origin, boolean superCall) { }

    private static boolean samePackage(String first,String second) {
        return first.substring(0,first.lastIndexOf('/')+1).equals(second.substring(0,second.lastIndexOf('/')+1));
    }
    private static int words(String[] parameters) {
        int count=1;for(String type:parameters)count+=type.equals("J")||type.equals("D")?2:1;return count;
    }
    private static boolean direct(Op op) { return op==Op.INVOKE_DIRECT||op==Op.INVOKE_DIRECT_RANGE; }
    private static int visibility(int a,int b) { int all=a|b;return (all&1)!=0?1:(all&4)!=0?4:0; }

    private static boolean targetAccessible(String target,String descriptor,String child,Map<String,Info> types) {
        Info info=types.get(target);Integer access=info==null?null:info.constructors.get(descriptor);
        if(info==null && target.startsWith("L") && target.endsWith(";")) {
            try(InputStream input=DexForwardingConstructors.class.getClassLoader().getResourceAsStream(target.substring(1,target.length()-1)+".class")) {
                if(input!=null) {
                    int[] found={-1};new ClassReader(input).accept(new ClassVisitor(Opcodes.ASM9) {
                        @Override public MethodVisitor visitMethod(int flags,String name,String desc,String signature,String[] exceptions) {
                            if(name.equals("<init>")&&desc.equals(descriptor))found[0]=flags;return null;
                        }
                    },ClassReader.SKIP_CODE|ClassReader.SKIP_DEBUG|ClassReader.SKIP_FRAMES);
                    if(found[0]>=0)access=found[0];
                }
            } catch(Exception ignored) { return false; }
        }
        return access!=null&&(access&2)==0&&((access&(1|4))!=0||samePackage(child,target));
    }

    private static boolean plan(String allocated,Method call,String caller,Map<String,Info> types,
            Map<Key,Bridge> bridges,boolean discovering,boolean superCall) {
        String target=call.getOwner(),desc=call.getDesc();
        var path=new ArrayList<String>();var seen=new HashSet<String>();
        for(String current=allocated;!current.equals(target);) {
            if(!seen.add(current)||seen.size()>32)return false;
            Info info=types.get(current);
            if(info==null||info.parent==null||(info.access&(0x200|0x2000))!=0)return false;
            Integer own=info.constructors.get(desc);
            if(own!=null&&!info.forwarding.contains(desc))return false;
            if(own!=null) {
                String from=path.isEmpty()?caller:path.get(path.size()-1);
                if(path.isEmpty()&&!superCall&&(own&1)==0&&!samePackage(from,current)&&!from.equals(current)||
                        (own&2)!=0&&!from.equals(current)||
                        (own&(1|4))==0&&!samePackage(from,current)&&!from.equals(current))return false;
            }
            path.add(current);current=info.parent;
        }
        if(path.isEmpty()||!targetAccessible(target,desc,path.get(path.size()-1),types))return false;
        for(String type:path)if(!types.get(type).constructors.containsKey(desc)) {
            var existing=bridges.get(new Key(type,desc));
            if(existing!=null&&!existing.target.equals(target)||!discovering&&existing==null)return false;
        }
        if(discovering)for(int i=0;i<path.size();i++) {
            String type=path.get(i);Info info=types.get(type);
            if(info.constructors.containsKey(desc))continue;
            var key=new Key(type,desc);var existing=bridges.get(key);
            int access=i==0?(superCall?4:samePackage(caller,type)?0:1):4;
            bridges.put(key,new Bridge(info.parent,target,call.getParameterTypes(),existing==null?access:visibility(access,existing.access)));
        }
        return true;
    }

    private static final class Tracker extends DexCodeVisitor {
        final Map<Integer,Allocation> pending=new HashMap<>();
        final String owner;final DexCodeNode code;final Map<String,Info> types;final Map<Key,Bridge> bridges;final boolean discovering;
        final Set<DexLabel> targets=new HashSet<>();
        int index;boolean rewrites;boolean flowing;
        Tracker(String owner,Method method,DexCodeNode code,Map<String,Info> types,Map<Key,Bridge> bridges,boolean discovering) {
            this.owner=owner;this.code=code;this.types=types;this.bridges=bridges;this.discovering=discovering;
            if(method.getName().equals("<init>")&&types.get(owner)!=null&&types.get(owner).parent!=null)
                pending.put(code.totalRegister-words(method.getParameterTypes()),new Allocation(types.get(owner).parent,this,true));
            code.accept(new DexCodeVisitor() {
                @Override public void visitJumpStmt(Op op,int a,int b,DexLabel label){targets.add(label);}
                @Override public void visitPackedSwitchStmt(Op op,int a,int first,DexLabel[] labels){targets.addAll(Arrays.asList(labels));}
                @Override public void visitSparseSwitchStmt(Op op,int a,int[] keys,DexLabel[] labels){targets.addAll(Arrays.asList(labels));}
                @Override public void visitTryCatch(DexLabel start,DexLabel end,DexLabel[] handlers,String[] names){targets.addAll(Arrays.asList(handlers));}
            });
        }
        void run(){
            var initial=new HashMap<>(pending);int size=code.stmts.size();
            if(size==0)return;
            if(size>20000){for(index=0;index<size;index++)code.stmts.get(index).accept(this);return;}
            var positions=new IdentityHashMap<DexLabel,Integer>();
            for(int i=0;i<size;i++){final int at=i;code.stmts.get(i).accept(new DexCodeVisitor(){@Override public void visitLabel(DexLabel label){positions.put(label,at);}});}
            var next=new ArrayList<List<Integer>>();var handlers=new ArrayList<Set<Integer>>();
            for(int i=0;i<size;i++) {
                var successors=new ArrayList<Integer>();next.add(successors);handlers.add(new HashSet<>());
                var statement=code.stmts.get(i);
                statement.accept(new DexCodeVisitor(){
                    void edge(DexLabel label){Integer target=positions.get(label);if(target!=null)successors.add(target);}
                    @Override public void visitJumpStmt(Op op,int a,int b,DexLabel label){edge(label);}
                    @Override public void visitPackedSwitchStmt(Op op,int a,int first,DexLabel[] labels){for(var label:labels)edge(label);}
                    @Override public void visitSparseSwitchStmt(Op op,int a,int[] keys,DexLabel[] labels){for(var label:labels)edge(label);}
                });
                String operation=statement.op==null?"":statement.op.name();
                if(i+1<size&&!operation.startsWith("GOTO")&&!operation.startsWith("RETURN")&&!operation.equals("THROW"))successors.add(i+1);
            }
            code.accept(new DexCodeVisitor(){
                @Override public void visitTryCatch(DexLabel start,DexLabel end,DexLabel[] destinations,String[] names){
                    Integer first=positions.get(start),last=positions.get(end);if(first==null||last==null)return;
                    for(var label:destinations){Integer handler=positions.get(label);if(handler!=null)for(int i=first;i<last;i++)handlers.get(i).add(handler);}
                }
            });
            var states=new ArrayList<Map<Integer,Allocation>>(Collections.nCopies(size,null));
            var work=new ArrayDeque<Integer>();var queued=new boolean[size];states.set(0,initial);work.add(0);queued[0]=true;
            flowing=true;int steps=0;
            while(!work.isEmpty()&&steps++<200000) {
                index=work.remove();queued[index]=false;pending.clear();pending.putAll(states.get(index));code.stmts.get(index).accept(this);
                for(int target:next.get(index))if(merge(states,target,pending)&&!queued[target]){work.add(target);queued[target]=true;}
                // An exception edge cannot prove that an uninitialized allocation survived.
                for(int target:handlers.get(index))if(merge(states,target,Map.of())&&!queued[target]){work.add(target);queued[target]=true;}
            }
            flowing=false;
            if(!work.isEmpty()){pending.clear();pending.putAll(initial);for(index=0;index<size;index++)code.stmts.get(index).accept(this);return;}
            // Only the fixed point can authorize a rewrite: every predecessor must carry
            // the identical allocation in the same register, including aliases and loops.
            for(index=0;index<size;index++)if(states.get(index)!=null&&code.stmts.get(index) instanceof com.googlecode.d2j.node.insn.MethodStmtNode){
                pending.clear();pending.putAll(states.get(index));code.stmts.get(index).accept(this);
            }
        }
        private static boolean merge(List<Map<Integer,Allocation>> states,int target,Map<Integer,Allocation> incoming) {
            var previous=states.get(target);
            if(previous==null){states.set(target,new HashMap<>(incoming));return true;}
            var intersection=new HashMap<>(previous);intersection.entrySet().removeIf(entry->!Objects.equals(incoming.get(entry.getKey()),entry.getValue()));
            if(intersection.equals(previous))return false;states.set(target,intersection);return true;
        }
        @Override public void visitLabel(DexLabel label){if(!flowing&&targets.contains(label))pending.clear();}
        private void clearDestination(Op op,int a) {
            pending.remove(a);
            String name=op.name();
            if(name.contains("WIDE")||name.contains("LONG")||name.contains("DOUBLE"))pending.remove(a+1);
        }
        @Override public void visitTypeStmt(Op op,int a,int b,String type) {
            if(op==Op.NEW_INSTANCE)pending.put(a,new Allocation(type,code.stmts.get(index),false));
            else if(op!=Op.CHECK_CAST)clearDestination(op,a);
        }
        @Override public void visitConstStmt(Op op,int a,Object value){clearDestination(op,a);}
        @Override public void visitStmt1R(Op op,int a){if(op.name().startsWith("MOVE"))clearDestination(op,a);else if(op.name().startsWith("RETURN")||op==Op.THROW)pending.clear();}
        @Override public void visitStmt0R(Op op){if(op==Op.RETURN_VOID)pending.clear();}
        @Override public void visitStmt2R(Op op,int a,int b) {
            if(op.name().startsWith("MOVE_OBJECT")){Allocation value=pending.get(b);if(value==null)pending.remove(a);else pending.put(a,value);}
            else clearDestination(op,a);
        }
        @Override public void visitStmt3R(Op op,int a,int b,int c){if(!op.name().startsWith("APUT"))clearDestination(op,a);}
        @Override public void visitStmt2R1N(Op op,int a,int b,int number){clearDestination(op,a);}
        @Override public void visitFieldStmt(Op op,int a,int b,Field field){if(op.name().contains("GET"))clearDestination(op,a);}
        @Override public void visitJumpStmt(Op op,int a,int b,DexLabel label){if(!flowing)pending.clear();}
        @Override public void visitPackedSwitchStmt(Op op,int a,int first,DexLabel[] labels){if(!flowing)pending.clear();}
        @Override public void visitSparseSwitchStmt(Op op,int a,int[] keys,DexLabel[] labels){if(!flowing)pending.clear();}
        @Override public void visitMethodStmt(Op op,int[] arguments,Method method) {
            if(!direct(op)||!method.getName().equals("<init>")||arguments.length==0)return;
            Allocation allocation=pending.get(arguments[0]);if(allocation==null)return;
            if(!flowing&&!allocation.type.equals(method.getOwner())&&plan(allocation.type,method,owner,types,bridges,discovering,allocation.superCall)) {
                rewrites=true;
                if(!discovering)code.stmts.set(index,new MethodStmtNode(op,arguments,
                        new Method(allocation.type,"<init>",method.getParameterTypes(),"V")));
            }
            pending.values().removeIf(value->value.origin==allocation.origin);
        }
    }

    static BaseDexFileReader reader(BaseDexFileReader original) {
        var types=new HashMap<String,Info>();
        original.accept(new DexFileVisitor() {
            @Override public DexClassVisitor visit(int access,String name,String parent,String[] interfaces) {
                var info=new Info(parent,access);types.put(name,info);
                return new DexClassVisitor() {
                    @Override public DexMethodVisitor visitMethod(int flags,Method method) {
                        if(!method.getName().equals("<init>"))return null;
                        info.constructors.put(method.getDesc(),flags);
                        return new DexMethodNode(flags,method) {
                            @Override public void visitEnd() {
                                if(codeNode==null||codeNode.tryStmts!=null&&!codeNode.tryStmts.isEmpty())return;
                                var statements=codeNode.stmts.stream().filter(s->s.op!=null).toList();
                                if(statements.size()!=2||!(statements.get(0) instanceof MethodStmtNode call)||!direct(call.op)||
                                        !call.method.getName().equals("<init>")||!call.method.getOwner().equals(parent)||
                                        !call.method.getDesc().equals(method.getDesc())||statements.get(1).op!=Op.RETURN_VOID)return;
                                int count=words(method.getParameterTypes()),start=codeNode.totalRegister-count;
                                if(call.args.length!=count)return;
                                for(int i=0;i<count;i++)if(call.args[i]!=start+i)return;
                                info.forwarding.add(method.getDesc());
                            }
                        };
                    }
                };
            }
        },DexFileReader.SKIP_DEBUG|DexFileReader.SKIP_ANNOTATION);
        var bridges=new LinkedHashMap<Key,Bridge>();boolean[] changed={false};
        original.accept(new DexFileVisitor() {
            @Override public DexClassVisitor visit(int flags,String owner,String parent,String[] interfaces) {
                return new DexClassVisitor() {
                    @Override public DexMethodVisitor visitMethod(int access,Method method) {
                        return new DexMethodNode(access,method) {
                            @Override public void visitEnd(){if(codeNode!=null){var tracker=new Tracker(owner,method,codeNode,types,bridges,true);tracker.run();changed[0]|=tracker.rewrites;}}
                        };
                    }
                };
            }
        },DexFileReader.SKIP_DEBUG|DexFileReader.SKIP_ANNOTATION);
        if(!changed[0])return original;
        return new BaseDexFileReader() {
            public int getDexVersion(){return original.getDexVersion();}
            public List<String> getClassNames(){return original.getClassNames();}
            public void accept(DexFileVisitor visitor){original.accept(wrap(visitor));}
            public void accept(DexFileVisitor visitor,int config){original.accept(wrap(visitor),config);}
            public void accept(DexFileVisitor visitor,int first,int second){original.accept(wrap(visitor),first,second);}
            DexFileVisitor wrap(DexFileVisitor visitor){return new DexFileVisitor(visitor) {
                @Override public DexClassVisitor visit(int flags,String owner,String parent,String[] interfaces){
                    var target=super.visit(flags,owner,parent,interfaces);if(target==null)return null;
                    return new DexClassVisitor(target) {
                        @Override public DexMethodVisitor visitMethod(int access,Method method){
                            var destination=super.visitMethod(access,method);if(destination==null)return null;
                            return new DexMethodNode(access,method){
                                @Override public void visitEnd(){if(codeNode!=null)new Tracker(owner,method,codeNode,types,bridges,false).run();accept(destination);destination.visitEnd();}
                            };
                        }
                        @Override public void visitEnd(){
                            for(var entry:bridges.entrySet())if(entry.getKey().owner.equals(owner)){
                                var bridge=entry.getValue();var method=target.visitMethod(0x10000|0x1000|bridge.access,
                                        new Method(owner,"<init>",bridge.parameters,"V"));
                                if(method!=null){var code=method.visitCode();if(code!=null){int count=words(bridge.parameters);code.visitRegister(count);
                                    int[] arguments=new int[count];for(int i=0;i<count;i++)arguments[i]=i;
                                    code.visitMethodStmt(Op.INVOKE_DIRECT_RANGE,arguments,new Method(bridge.parent,"<init>",bridge.parameters,"V"));
                                    code.visitStmt0R(Op.RETURN_VOID);code.visitEnd();}method.visitEnd();}
                            }
                            super.visitEnd();
                        }
                    };
                }
            };}
        };
    }
}
