package tv.engine;

import android.graphics.drawable.*;

public final class DrawableHostRegression {
    private static int checks;
    private static void check(boolean condition, String label) {
        if (!condition) throw new AssertionError(label);
        checks++;
        System.out.println("PASS " + label);
    }
    public static void main(String[] args) {
        Drawable[] source = { new GradientDrawable(), new GradientDrawable() };
        LayerDrawable layers = new LayerDrawable(source);
        source[0] = null;
        check(layers.getNumberOfLayers() == 2 && layers.getDrawable(0) != null, "Layer arrays are retained independently from caller mutation");
        layers.setId(0, 10); layers.setId(1, 10);
        check(layers.findDrawableByLayerId(10) == layers.getDrawable(1) && layers.findDrawableByLayerId(20) == null,
            "Layer IDs resolve from the topmost matching layer and preserve missing results");
        layers.setLayerInset(0, 1, 2, 3, 4);
        LayerDrawable clone = (LayerDrawable) layers.getConstantState().newDrawable();
        layers.setLayerInset(0, 9, 9, 9, 9);
        check(clone.getLayerInsetLeft(0) == 1 && clone.getLayerInsetBottom(0) == 4 && clone.getId(1) == 10 &&
            clone.getDrawable(0) != layers.getDrawable(0), "Layer constant state snapshots values and clones owned drawable state");
        StateListDrawable state = new StateListDrawable();
        Drawable selected = new GradientDrawable(), normal = new GradientDrawable();
        state.addState(new int[] { 1 }, selected); state.addState(new int[0], normal);
        LayerDrawable stateLayers = new LayerDrawable(new Drawable[] { state });
        stateLayers.setState(new int[] { 1 });
        check(stateLayers.isStateful() && state.getCurrent() == selected, "Explicit layer state changes propagate without manufacturing clicks");
        int[] colors={0xff010203,0xff040506};float[] stops={0f,1f};
        var gradient=new android.graphics.LinearGradient(0,1,2,3,colors,stops,android.graphics.Shader.TileMode.CLAMP);
        colors[0]=0;stops[0]=.5f;int[] exported=gradient.getColors();exported[1]=0;
        check(gradient.getColors()[0]==0xff010203&&gradient.getColors()[1]==0xff040506&&gradient.getPositions()[0]==0f,
            "Linear gradient metadata owns its stops and exported arrays cannot mutate adapter graphics");
        var paint=new android.graphics.Paint();paint.setShader(gradient);
        check(paint.getShader()==gradient,"Paint retains the actual gradient shader metadata");
        System.out.println(checks + " drawable host checks passed");
    }
}
