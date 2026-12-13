package tv.engine;

import com.googlecode.d2j.Method;
import com.googlecode.d2j.node.DexMethodNode;
import com.googlecode.d2j.node.insn.DexStmtNode;
import com.googlecode.d2j.node.insn.MethodStmtNode;
import com.googlecode.d2j.node.insn.TypeStmtNode;
import com.googlecode.d2j.reader.BaseDexFileReader;
import com.googlecode.d2j.reader.DexFileReader;
import com.googlecode.d2j.reader.Op;
import com.googlecode.d2j.visitors.*;
import java.io.IOException;
import java.util.*;

/** Restores trivial constructors inlined by DEX optimizers to a JVM-representable call. */
final class DexConstructorNormalizer {
    private record Constructor(String parent, int access) { }
    private record Type(String parent, int access, boolean declaresConstructor) { }

    static BaseDexFileReader reader(byte[] bytes) throws IOException {
        return reader(new DexFileReader(bytes));
    }

    static BaseDexFileReader reader(BaseDexFileReader original) {
        var trivial = new HashMap<String, Constructor>();
        var types = new HashMap<String, Type>();
        original.accept(new DexFileVisitor() {
            @Override public DexClassVisitor visit(int access, String name, String parent, String[] interfaces) {
                types.put(name, new Type(parent, access, false));
                return new DexClassVisitor() {
                    @Override public DexMethodVisitor visitMethod(int flags, Method method) {
                        if (method.getName().equals("<init>")) types.put(name, new Type(parent, access, true));
                        if (!method.getName().equals("<init>") || !method.getDesc().equals("()V")) return null;
                        return new DexMethodNode(flags, method) {
                            @Override public void visitEnd() {
                                if (codeNode == null || codeNode.tryStmts != null && !codeNode.tryStmts.isEmpty()) return;
                                var instructions = codeNode.stmts.stream().filter(s -> s.op != null).toList();
                                if (instructions.size() == 2 && instructions.get(0) instanceof MethodStmtNode call &&
                                    direct(call.op) && call.method.getName().equals("<init>") && call.method.getDesc().equals("()V") &&
                                    Objects.equals(parent, call.method.getOwner()) && call.args.length == 1 &&
                                    call.args[0] == codeNode.totalRegister - 1 && instructions.get(1).op == Op.RETURN_VOID)
                                    trivial.put(name, new Constructor(parent, flags));
                            }
                        };
                    }
                };
            }
        }, DexFileReader.SKIP_DEBUG | DexFileReader.SKIP_ANNOTATION);
        var synthesized = new HashSet<String>();
        original.accept(new DexFileVisitor() {
            @Override public DexClassVisitor visit(int flags, String owner, String parent, String[] interfaces) {
                return new DexClassVisitor() {
                    @Override public DexMethodVisitor visitMethod(int access, Method method) {
                        return new DexMethodNode(access, method) {
                            @Override public void visitEnd() {
                                if (codeNode == null) return;
                                DexStmtNode previous = null;
                                for (var statement : codeNode.stmts) {
                                    if (statement.op == null) { previous = null; continue; }
                                    if (inlinedPair(previous, statement)) {
                                        var allocation = (TypeStmtNode)previous;
                                        var call = (MethodStmtNode)statement;
                                        var type = types.get(allocation.type);
                                        if (type != null && !type.declaresConstructor &&
                                                (type.access & (0x200 | 0x400 | 0x2000 | 0x4000)) == 0 &&
                                                "Ljava/lang/Object;".equals(type.parent) && type.parent.equals(call.method.getOwner()) &&
                                                ((type.access & 1) != 0 || samePackage(owner, allocation.type))) synthesized.add(allocation.type);
                                    }
                                    previous = statement;
                                }
                            }
                        };
                    }
                };
            }
        }, DexFileReader.SKIP_DEBUG | DexFileReader.SKIP_ANNOTATION);
        for (String name : synthesized) trivial.put(name, new Constructor("Ljava/lang/Object;", types.get(name).access & 1));
        if (trivial.isEmpty()) return DexForwardingConstructors.reader(original);
        return DexForwardingConstructors.reader(new BaseDexFileReader() {
            public int getDexVersion() { return original.getDexVersion(); }
            public List<String> getClassNames() { return original.getClassNames(); }
            public void accept(DexFileVisitor visitor) { original.accept(wrap(visitor)); }
            public void accept(DexFileVisitor visitor, int config) { original.accept(wrap(visitor), config); }
            public void accept(DexFileVisitor visitor, int first, int second) { original.accept(wrap(visitor), first, second); }
            private DexFileVisitor wrap(DexFileVisitor visitor) {
                return new DexFileVisitor(visitor) {
                    @Override public DexClassVisitor visit(int flags, String owner, String parent, String[] interfaces) {
                        var target = super.visit(flags, owner, parent, interfaces);
                        if (target == null) return null;
                        return new DexClassVisitor(target) {
                            @Override public void visitEnd() {
                                if (synthesized.contains(owner)) {
                                    // R8 can remove a class's only constructor entirely. The original
                                    // allocation explicitly invokes Object(), so this bridge has no
                                    // user-code side effects. Public types can be allocated from other packages.
                                    var method = target.visitMethod(0x10000 | 0x1000 | (flags & 1), new Method(owner, "<init>", new String[0], "V"));
                                    if (method != null) {
                                        var code = method.visitCode();
                                        if (code != null) {
                                            code.visitRegister(1);
                                            code.visitMethodStmt(Op.INVOKE_DIRECT, new int[]{0}, new Method("Ljava/lang/Object;", "<init>", new String[0], "V"));
                                            code.visitStmt0R(Op.RETURN_VOID);
                                            code.visitEnd();
                                        }
                                        method.visitEnd();
                                    }
                                }
                                super.visitEnd();
                            }
                            @Override public DexMethodVisitor visitMethod(int access, Method method) {
                                var destination = super.visitMethod(access, method);
                                if (destination == null) return null;
                                return new DexMethodNode(access, method) {
                                    @Override public void visitEnd() {
                                        if (codeNode != null) {
                                            DexStmtNode previous = null;
                                            for (int index = 0; index < codeNode.stmts.size(); index++) {
                                                var statement = codeNode.stmts.get(index);
                                                if (statement.op == null) { previous = null; continue; }
                                                if (inlinedPair(previous, statement)) {
                                                    var call = (MethodStmtNode)statement;
                                                    var allocation = (TypeStmtNode)previous;
                                                    Constructor constructor = trivial.get(allocation.type);
                                                    if (constructor != null && Objects.equals(constructor.parent, call.method.getOwner()) &&
                                                        ((constructor.access & 1) != 0 || owner.equals(allocation.type) ||
                                                            (constructor.access & 2) == 0 && samePackage(owner, allocation.type))) {
                                                        // The replacement is proven to do exactly the same super call,
                                                        // with no field initialization or other user-code side effects.
                                                        codeNode.stmts.set(index, new MethodStmtNode(call.op, call.args,
                                                                new Method(allocation.type, "<init>", new String[0], "V")));
                                                    }
                                                }
                                                previous = statement;
                                            }
                                        }
                                        accept(destination);
                                        destination.visitEnd();
                                    }
                                };
                            }
                        };
                    }
                };
            }
        });
    }

    private static boolean direct(Op op) { return op == Op.INVOKE_DIRECT || op == Op.INVOKE_DIRECT_RANGE; }
    private static boolean samePackage(String first, String second) {
        return first.substring(0, first.lastIndexOf('/') + 1).equals(second.substring(0, second.lastIndexOf('/') + 1));
    }
    private static boolean inlinedPair(DexStmtNode previous, DexStmtNode statement) {
        return statement instanceof MethodStmtNode call && direct(call.op) && call.method.getName().equals("<init>") &&
                call.method.getDesc().equals("()V") && previous instanceof TypeStmtNode allocation &&
                allocation.op == Op.NEW_INSTANCE && call.args.length == 1 && call.args[0] == allocation.a;
    }
}
