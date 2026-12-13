package android.graphics.drawable;

/** Retains layered drawable metadata for headless adapter initialization; performs no rendering or user input. */
public class LayerDrawable extends Drawable {
    private final Drawable[] layers;
    private final int[] ids;
    private final int[][] insets;

    public LayerDrawable(Drawable[] values) {
        layers = java.util.Objects.requireNonNull(values, "layers").clone();
        ids = new int[layers.length];
        java.util.Arrays.fill(ids, -1);
        insets = new int[layers.length][4];
    }
    public int getNumberOfLayers() { return layers.length; }
    public Drawable getDrawable(int index) { return layers[index]; }
    public void setDrawable(int index, Drawable drawable) { layers[index] = drawable; }
    public int getId(int index) { return ids[index]; }
    public void setId(int index, int id) { ids[index] = id; }
    public Drawable findDrawableByLayerId(int id) {
        for (int i = ids.length - 1; i >= 0; i--) if (ids[i] == id) return layers[i];
        return null;
    }
    public boolean setDrawableByLayerId(int id, Drawable drawable) {
        for (int i = ids.length - 1; i >= 0; i--) if (ids[i] == id) { layers[i] = drawable; return true; }
        return false;
    }
    public void setLayerInset(int index, int left, int top, int right, int bottom) {
        insets[index] = new int[] {left, top, right, bottom};
    }
    public int getLayerInsetLeft(int index) { return insets[index][0]; }
    public int getLayerInsetTop(int index) { return insets[index][1]; }
    public int getLayerInsetRight(int index) { return insets[index][2]; }
    public int getLayerInsetBottom(int index) { return insets[index][3]; }
    @Override public boolean isStateful() {
        for (Drawable layer : layers) if (layer != null && layer.isStateful()) return true;
        return false;
    }
    @Override protected boolean onStateChange(int[] value) {
        boolean changed = false;
        for (Drawable layer : layers) if (layer != null) changed |= layer.setState(value);
        return changed;
    }
    @Override public ConstantState getConstantState() {
        ConstantState[] states = new ConstantState[layers.length];
        int[] savedIds = ids.clone();
        int[][] savedInsets = new int[insets.length][];
        for (int i = 0; i < layers.length; i++) {
            if (layers[i] != null && (states[i] = layers[i].getConstantState()) == null) return null;
            savedInsets[i] = insets[i].clone();
        }
        return new ConstantState() {
            public Drawable newDrawable() {
                Drawable[] copies = new Drawable[states.length];
                for (int i = 0; i < copies.length; i++) if (states[i] != null) copies[i] = states[i].newDrawable();
                LayerDrawable copy = new LayerDrawable(copies);
                for (int i = 0; i < copies.length; i++) {
                    copy.setId(i, savedIds[i]);
                    int[] inset = savedInsets[i];
                    copy.setLayerInset(i, inset[0], inset[1], inset[2], inset[3]);
                }
                return copy;
            }
        };
    }
}
