Shader "Free Avatar Optimizer/Master Atlas"
{
    Properties { _MainTex ("Atlas", 2D) = "white" {} }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" }

        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex;

        fixed4 Opaque(v2f_img input) : SV_Target
        {
            fixed4 color = tex2D(_MainTex, input.uv);
            clip(color.a - 0.999);
            return color;
        }

        fixed4 Translucent(v2f_img input) : SV_Target
        {
            fixed4 color = tex2D(_MainTex, input.uv);
            if (color.a >= 0.999 || color.a <= 0)
                discard;
            return color;
        }
        ENDCG

        Pass
        {
            ZWrite On
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Opaque
            ENDCG
        }

        Pass
        {
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Translucent
            ENDCG
        }
    }
}
