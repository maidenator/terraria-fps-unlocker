// Compiled with Windows SDK fxc.exe:
//   fxc.exe /T fx_2_0 /Fo GpuLightComposite.fxb GpuLightComposite.fx
// Embedded as static byte[] in GpuLightShaderBytecode.cs so builds do not require fxc.exe.

sampler2D AlbedoSampler : register(s0);
texture2D LightMapTexture;
sampler2D LightSampler : register(s1) = sampler_state
{
    Texture = <LightMapTexture>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = None;
    AddressU = Clamp;
    AddressV = Clamp;
};

// xy = (targetWidth / (16 * lightWidth), targetHeight / (16 * lightHeight))
// zw = ((targetPosX / 16 - areaX) / lightWidth, (targetPosY / 16 - areaY) / lightHeight)
float4 LightTransform;

float4 MainPS(float4 color : COLOR0, float2 texCoord : TEXCOORD0) : COLOR0
{
    float4 albedo = tex2D(AlbedoSampler, texCoord) * color;
    float2 lightUV = texCoord * LightTransform.xy + LightTransform.zw;
    float3 light = tex2D(LightSampler, lightUV).rgb;
    return float4(albedo.rgb * light, albedo.a);
}

technique LightComposite
{
    pass P0
    {
        PixelShader = compile ps_2_0 MainPS();
    }
}
