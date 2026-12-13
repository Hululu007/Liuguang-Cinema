package android.graphics;

import java.util.Objects;

/** Read-only gradient metadata used by adapter-generated graphics in the desktop host. */
public final class LinearGradient extends Shader {
    public final float x0, y0, x1, y1;
    public final TileMode tileMode;
    private final int[] colors;
    private final float[] positions;
    public LinearGradient(float x0,float y0,float x1,float y1,int[] colors,float[] positions,TileMode tileMode) {
        Objects.requireNonNull(colors,"colors");
        if(colors.length<2 || positions!=null && positions.length!=colors.length)
            throw new IllegalArgumentException("Gradient needs matching color stops");
        this.x0=x0;this.y0=y0;this.x1=x1;this.y1=y1;this.colors=colors.clone();
        this.positions=positions==null?null:positions.clone();this.tileMode=Objects.requireNonNull(tileMode,"tileMode");
    }
    public LinearGradient(float x0,float y0,float x1,float y1,int color0,int color1,TileMode tileMode) {
        this(x0,y0,x1,y1,new int[]{color0,color1},null,tileMode);
    }
    public int[] getColors(){return colors.clone();}
    public float[] getPositions(){return positions==null?null:positions.clone();}
}
