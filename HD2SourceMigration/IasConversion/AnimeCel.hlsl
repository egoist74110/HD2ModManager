// World pass, same vertex signature and exposure contract as the flat shader.
// The green channel of the linear surface map separates luminous cores from shells.
Texture2D<float4> baseMap : register(t0);
Texture2D<float4> surfaceMap : register(t1);
Texture2D<float4> exposureMap : register(t4);
SamplerState surfaceSampler : register(s0);

struct Pixel {
    float4 position : SV_Position;
    float4 world : TEXCOORD0;
    float3 normal : TEXCOORD1;
    float4 uv : TEXCOORD2;
};

float4 main(Pixel p) : SV_Target0 {
    float3 base = saturate(baseMap.Sample(surfaceSampler,p.uv.xy).rgb);
    uint w,h;
    exposureMap.GetDimensions(w,h);
    float exposure=1;
    if (w==1 && h==1) {
        float x=exposureMap.Load(int3(0,0,0)).x;
        if (x>0 && x<65504) exposure=max(x,.0001);
    }
    float luma=dot(base,float3(.2126,.7152,.0722));
    float3 color=saturate(lerp(luma.xxx,base,1.15))*.38;

    float3 n=p.normal*rsqrt(max(dot(p.normal,p.normal),1e-6));
    float light=dot(n,float3(-.28,-.32,.905));
    float band=smoothstep(-.12,.055,light);
    float3 shade=lerp(float3(.58,.64,.76),float3(.97,.97,.985),band);
    shade+=smoothstep(.48,.94,light)*float3(.135,.115,.08);

    // Projected foreshortening, independent of object scale and camera roll.
    // Silhouettes stay inside the triangle. Degenerate inputs get no ink.
    float3 dx=ddx(p.world.xyz), dy=ddy(p.world.xyz);
    float sum=dot(dx,dx)+dot(dy,dy);
    float facing=sum>1e-12 ? saturate(2*length(cross(dx,dy))/sum) : 1;
    float ink=1-smoothstep(.08,.39,facing);
    float rim=smoothstep(.22,.48,facing)*(1-smoothstep(.48,.75,facing));
    float3 shell=color*shade+rim*.018*float3(.74,.84,1);
    shell=lerp(shell,shell*.25+float3(.004,.004,.007),ink);
    float core=saturate(surfaceMap.Sample(surfaceSampler,p.uv.xy).g);
    return float4(lerp(shell,color*3.8,core)/exposure,1);
}
