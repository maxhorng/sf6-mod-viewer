using System.Numerics;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

public sealed class GpuPart
{
    public required string Label { get; init; }
    public required FileLocation Location { get; init; }
    public string MeshPath = "";
    /// <summary>The part's LOD0 geometry on the CPU (Erase mode picks triangles on it).</summary>
    public MeshData Mesh = null!;
    /// <summary>Triangles removed in Erase mode (LOD0 triangle numbers): drawn as zero-area triangles.</summary>
    public HashSet<int> Erased = [];
    /// <summary>Body shape (Edit tab): the moved bind-pose positions drawn instead of <see cref="MeshData.Positions"/>, or null</summary>
    public float[]? ShapedPositions;
    /// <summary>The bind-pose positions drawn now</summary>
    public float[] Positions => ShapedPositions ?? Mesh.Positions;
    /// <summary>Vertices in the vertex buffer (the ones LOD0 uses)</summary>
    public int UploadedVertices;
    public bool Visible = true;
    public uint Vao, Vbo, Ebo;
    public int Triangles;
    /// <summary>Skinning: weighted-bone slot → (skeleton bone, inverse bind). Empty for a mesh without weights.</summary>
    public (int bone, Matrix4x4 inverseBind)[] Palette = [];
    public uint PaletteTex;
    public required List<(int start, int count, CpuMaterial mat, int group)> Draws { get; init; }
    /// <summary>Mesh groups. Some groups are alternative versions of a prop (e.g. a walkman on the thigh / in the hand);
    /// the game shows one at a time, so duplicates start hidden.</summary>
    public SortedSet<int> HiddenGroups = [];
    public IEnumerable<int> Groups => Draws.Select(d => d.group).Distinct().Order();
    public string GroupMaterials(int g) => string.Join(", ", Draws.Where(d => d.group == g).Select(d => d.mat.Name).Distinct());
}

public enum ViewMode { Lit = 0, Albedo = 1, Normals = 2, Uv = 3 }

/// <summary>Draws the loaded model. Textures are cached by key (location + timestamp), so a reload only re-uploads changed textures.</summary>
public sealed unsafe class ModelRenderer : IDisposable
{
    private const int FloatsPerVertex = 26; // pos3 nrm3 tan4 uv2 boneIdx6 boneWeight6 uv1(2)

    private readonly GL _gl;
    private readonly uint _prog;
    private readonly int _uVp, _uLightDir, _uAmbient, _uCamPos, _uAlphaTest, _uAlphaRef, _uUseNormalMap, _uMode, _uHasAlbedo;
    private readonly int _uTint, _uHasTint, _uWholeTint, _uSoftAlpha, _uSkinned, _uSurface, _uMetal, _uSpecular, _uRoughScale, _uSkin, _uRoughMul, _uEye, _uSkinBump, _uBaseColor, _uSpecMul, _uCmaskUv1, _uTintLayers;
    private readonly int _uShadows, _uHdr, _uShadowPass, _uLightVP;
    private readonly int _uEditMode, _uEditColor, _uEditAmount, _uEditBright, _uHighlight, _uOpacity, _uRegions, _uRegion, _uHighlightSlot, _uHasPaint;
    private readonly float[] _regionScratch = new float[32];
    private uint _shadowFbo, _shadowTex;
    private int _shadowSize;
    private float[] _paletteScratch = [];
    private readonly uint _white, _flatNormal, _black;
    private readonly Dictionary<string, uint> _textures = [];

    public List<GpuPart> Parts { get; private set; } = [];
    /// <summary>Merged skeleton of all parts. Pose it (Skeleton.Pose / SetBindPose) before Draw.</summary>
    public Skeleton Skeleton { get; private set; } = new();
    public IReadOnlyCollection<string> TextureKeys => _textures.Keys;
    public int TextureCount => _textures.Count;
    /// <summary>Preview color edits ("part label|material" → edit), see <see cref="MaterialEdit"/></summary>
    public Dictionary<string, MaterialEdit>? Edits { get; set; }
    /// <summary>Material drawn highlighted ("part label|material"), e.g. while its row in the Recolor tab is hovered</summary>
    public string? Highlight { get; set; }
    /// <summary>With <see cref="Highlight"/>: only this color region of the material (-1 = the whole material)</summary>
    public int HighlightSlot { get; set; } = -1;
    /// <summary>Paint mode: the GL texture of each painted material ("part label|material" → sRGB RGBA in its UV space), drawn over its color</summary>
    public Dictionary<string, uint> PaintTextures { get; } = [];
    /// <summary>Strict mode found problems: nothing is drawn, as the game would show nothing</summary>
    public bool Suppressed { get; set; }

    public ModelRenderer(GL gl)
    {
        _gl = gl;
        _white = GpuTexture.Solid(gl, 200, 200, 200, 255, srgb: true);
        _flatNormal = GpuTexture.Solid(gl, 128, 128, 255, 255);
        _black = GpuTexture.Solid(gl, 0, 0, 0, 0);

        _prog = GlUtil.CompileProgram(gl, """
            #version 330 core
            layout(location=0) in vec3 aPos;
            layout(location=1) in vec3 aNrm;
            layout(location=2) in vec4 aTan;
            layout(location=3) in vec2 aUv;
            layout(location=4) in vec3 aIdx0;
            layout(location=5) in vec3 aIdx1;
            layout(location=6) in vec3 aW0;
            layout(location=7) in vec3 aW1;
            layout(location=8) in vec2 aUv1;   // second UV set (some color masks are laid out on it)
            uniform mat4 uVP;
            uniform bool uSkinned;
            uniform sampler2D uPalette;   // 4 texels (rows) per bone matrix
            out vec3 vPos; out vec3 vNrm; out vec4 vTan; out vec2 vUv; out vec2 vUv1;
            mat4 boneMatrix(float i) {
                int x = int(i) * 4;
                return mat4(texelFetch(uPalette, ivec2(x, 0), 0), texelFetch(uPalette, ivec2(x + 1, 0), 0),
                            texelFetch(uPalette, ivec2(x + 2, 0), 0), texelFetch(uPalette, ivec2(x + 3, 0), 0));
            }
            void main() {
                vec3 pos = aPos, nrm = aNrm, tan = aTan.xyz;
                if (uSkinned) {
                    float wsum = aW0.x + aW0.y + aW0.z + aW1.x + aW1.y + aW1.z;
                    if (wsum > 0.0) {
                        mat4 m = (boneMatrix(aIdx0.x) * aW0.x + boneMatrix(aIdx0.y) * aW0.y + boneMatrix(aIdx0.z) * aW0.z
                                + boneMatrix(aIdx1.x) * aW1.x + boneMatrix(aIdx1.y) * aW1.y + boneMatrix(aIdx1.z) * aW1.z) / wsum;
                        pos = (m * vec4(aPos, 1.0)).xyz;
                        nrm = mat3(m) * aNrm;
                        tan = mat3(m) * aTan.xyz;
                    }
                }
                vPos = pos; vNrm = nrm; vTan = vec4(tan, aTan.w); vUv = aUv; vUv1 = aUv1;
                gl_Position = uVP * vec4(pos, 1.0);
            }
            """, """
            #version 330 core
            in vec3 vPos; in vec3 vNrm; in vec4 vTan; in vec2 vUv; in vec2 vUv1;
            uniform sampler2D uAlbedo, uNormal, uAtos, uCmask, uCmask2;
            uniform vec4 uTint[8];          // costume colors: rgb = linear color (0.5 neutral), w = blend weight
            uniform bool uHasTint, uWholeTint, uSoftAlpha;
            uniform bool uCmaskUv1;
            uniform bool uTintLayers;  // mdf2 CustomizeColor_BlendSwitch = 0    // mdf2 CustomizeColor_UseSecondaryUV: the color masks use the second UV set
            uniform vec3 uLightDir, uCamPos;
            uniform float uAmbient, uAlphaRef;
            uniform bool uAlphaTest, uUseNormalMap, uHasAlbedo;
            uniform int uMode;
            uniform int uSurface;      // 0 opaque, 1 sheer cloth, 2 glass
            uniform float uMetal, uSpecular, uRoughScale, uRoughMul;
            uniform float uSpecMul;    // per-material highlight strength (hair PrimalySpecularColor)
            uniform vec3 uBaseColor;   // material BaseColor, multiplies the albedo
            uniform float uSkinBump;   // skin normal-map strength (mods often carve deep muscle relief)
            uniform bool uSkin;
            uniform bool uEye;         // eyeballs: shadows from the brow, bangs or glasses are kept faint (blocky in the shadow map, near black otherwise)
            uniform sampler2D uShadowMap;   // key light depth
            uniform mat4 uLightVP;
            uniform bool uShadows, uHdr, uShadowPass;
            uniform int uEditMode;        // Recolor tab: -1 none, 0 tint (multiply), 1 recolor (brightness of the original, new color), 2 hue
            uniform vec3 uEditColor;      // linear; hue mode: (turns, saturation, 0)
            uniform float uEditAmount, uEditBright;
            uniform bool uHighlight;
            uniform float uOpacity;       // Recolor tab: see-through (1 = as the material is); the game dithers it like alpha test
            uniform bool uRegions;        // Edit tab: color regions with their own look
            uniform vec4 uRegion[8];      // per color mask channel: x opacity, y metal (-1 keeps), z gloss (-1 keeps)
            uniform int uHighlightSlot;   // -1, or the color region to highlight
            uniform sampler2D uPaint;     // Paint mode: color (rgb, sRGB texture) and coverage (a) in the material's UV space
            uniform bool uHasPaint;
            out vec4 o;

            // Key-light shadow with a soft 5x5 filter
            float shadowFactor(vec3 N) {
                if (!uShadows) return 1.0;
                vec4 lp = uLightVP * vec4(vPos + N * 0.006, 1.0);
                vec3 c = lp.xyz / lp.w * 0.5 + 0.5;
                if (c.x <= 0.0 || c.y <= 0.0 || c.x >= 1.0 || c.y >= 1.0 || c.z >= 1.0) return 1.0;
                vec2 ts = 1.0 / vec2(textureSize(uShadowMap, 0));
                float sum = 0.0;
                for (int x = -2; x <= 2; x++)
                    for (int y = -2; y <= 2; y++)
                        sum += c.z - 0.0012 > texture(uShadowMap, c.xy + vec2(x, y) * ts * 1.25).r ? 0.0 : 1.0;
                return sum / 25.0;
            }

            // SF6 costume colors: each CMASK channel picks where a color goes. Linear 0.5 is neutral
            // (the mdf2 default; sRGB 0.73 in the presets), so the blend is albedo * color * 2 in linear space.
            vec3 applyTint(vec3 albedoLinear) {
                if (!uHasTint) return albedoLinear;
                vec3 a = albedoLinear;
                if (uWholeTint) {
                    a = mix(a, a * uTint[0].rgb * 2.0, uTint[0].w);
                } else {
                    vec2 cuv = uCmaskUv1 ? vUv1 : vUv;
                    vec4 m1 = texture(uCmask, cuv);
                    vec4 m2 = texture(uCmask2, cuv);
                    // mdf2 CustomizeColor_BlendSwitch = 1: each channel multiplies the result so far (Guile's suit).
                    // = 0: layers, each channel recolors the ORIGINAL albedo and is laid over the result so far, so an
                    // overlay (Yasmine's pink hair tips, slot 1) is not multiplied into the base color under it (black, slot 0)
                    vec3 base = albedoLinear;
                    for (int i = 0; i < 4; i++) a = mix(a, (uTintLayers ? base : a) * uTint[i].rgb * 2.0, m1[i] * uTint[i].w);
                    for (int i = 0; i < 4; i++) a = mix(a, (uTintLayers ? base : a) * uTint[i + 4].rgb * 2.0, m2[i] * uTint[i + 4].w);
                }
                return clamp(a, 0.0, 1.0);
            }

            vec3 rgb2hsv(vec3 c) {
                vec4 K = vec4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
                vec4 p = mix(vec4(c.bg, K.wz), vec4(c.gb, K.xy), step(c.b, c.g));
                vec4 q = mix(vec4(p.xyw, c.r), vec4(c.r, p.yzx), step(p.x, c.r));
                float d = q.x - min(q.w, q.y);
                return vec3(abs(q.z + (q.w - q.y) / (6.0 * d + 1e-10)), d / (q.x + 1e-10), q.x);
            }
            vec3 hsv2rgb(vec3 c) {
                vec3 p = abs(fract(c.xxx + vec3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
                return c.z * mix(vec3(1.0), clamp(p - 1.0, 0.0, 1.0), c.y);
            }

            vec3 applyEdit(vec3 a) {
                if (uEditMode < 0) return a;
                vec3 e;
                if (uEditMode == 0) e = a * uEditColor * 2.0;
                else if (uEditMode == 2) {
                    // Hue shift in display (gamma) space, where the color wheel looks even
                    vec3 hsv = rgb2hsv(pow(clamp(a, 0.0, 1.0), vec3(1.0 / 2.2)));
                    hsv.x = fract(hsv.x + uEditColor.x);
                    hsv.y = clamp(hsv.y * uEditColor.y, 0.0, 1.0);
                    hsv.z *= uEditBright;
                    e = pow(clamp(hsv2rgb(hsv), 0.0, 1.0), vec3(2.2));
                }
                else {
                    // Brightness of the original, about 0.2 for a typical cloth texture, mapped so that mid tones take
                    // the chosen color as is and the shading (folds, seams) stays
                    float lum = dot(a, vec3(0.2126, 0.7152, 0.0722));
                    e = uEditColor * clamp(pow(lum / 0.2, 0.75), 0.0, 2.5) * uEditBright;
                }
                return clamp(mix(a, e, uEditAmount), 0.0, 1.0);
            }

            void main() {
                // Alpha test via alpha-to-coverage: fwidth sharpens the edge, so hair strands stay thin and don't vanish at a distance
                float rw[8] = float[8](0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0);   // how much each color region covers here
                if (uRegions || uHighlightSlot >= 0) {
                    vec2 ruv = uCmaskUv1 ? vUv1 : vUv;
                    vec4 r1 = texture(uCmask, ruv), r2 = texture(uCmask2, ruv);
                    for (int i = 0; i < 4; i++) { rw[i] = r1[i]; rw[i + 4] = r2[i]; }
                }
                float alpha = 1.0;
                if (uAlphaTest) {
                    float a = texture(uAtos, vUv).r;
                    // The game dithers alpha-tested materials, so a mid-gray alpha reads as see-through (wet / sheer cloth).
                    // Mostly-binary masks keep a sharp edge; real partial alpha becomes coverage (alpha-to-coverage).
                    float sharp = clamp((a - uAlphaRef) / max(fwidth(a), 0.0001) + 0.5, 0.0, 1.0);
                    float partial = 1.0 - smoothstep(0.0, 0.25, abs(a - 0.5) - 0.2);   // 1 when a is clearly between 0 and 1
                    alpha = uSoftAlpha ? clamp(a * 4.0 - 0.1, 0.0, 1.0) : mix(sharp, a, partial);   // hair: strands read nearly opaque, as in game
                    if (uSurface == 1) alpha = a;                       // sheer: opacity straight from the map
                    if (uSurface == 2) alpha = min(a, 1.0) * 0.45;      // glass: mostly clear
                }
                alpha *= uOpacity;
                if (uRegions) for (int i = 0; i < 8; i++) alpha *= mix(1.0, uRegion[i].x, rw[i]);
                if ((uAlphaTest || uOpacity < 1.0 || uRegions) && (alpha <= 0.01 || (uShadowPass && alpha < 0.5))) discard;
                if (uShadowPass) { o = vec4(1.0); return; }

                vec3 V = normalize(uCamPos - vPos);
                vec3 N = normalize(vNrm);
                if (dot(N, V) < 0.0) N = -N;                 // show back faces with the normal flipped (two-sided preview)
                vec3 Ng = N;

                vec4 nrrc = texture(uNormal, vUv);
                // SF6 NRRC (BC7): R = roughness, G = normal Y, B = cavity, A = normal X
                float rough = uUseNormalMap ? clamp(nrrc.r, 0.04, 1.0) : 0.6;
                float cavity = uUseNormalMap ? nrrc.b : 1.0;
                if (uUseNormalMap) {
                    vec2 nxy = (nrrc.ag * 2.0 - 1.0) * vec2(1.0, -1.0);   // DirectX-style normal map: green points down
                    float nz = sqrt(max(0.0, 1.0 - dot(nxy, nxy)));
                    vec3 T = normalize(vTan.xyz - N * dot(N, vTan.xyz));
                    vec3 B = cross(N, T) * (vTan.w < 0.0 ? -1.0 : 1.0);
                    N = normalize(T * nxy.x + B * nxy.y + N * nz);
                    if (uSkin) N = normalize(mix(Ng, N, uSkinBump));
                }

                vec3 albedo = applyEdit(applyTint(texture(uAlbedo, vUv).rgb) * uBaseColor);     // sRGB textures arrive linear
                if (uHasPaint) { vec4 pt = texture(uPaint, vUv); albedo = mix(albedo, pt.rgb, pt.a); }
                if (uHighlight) albedo = mix(albedo, vec3(0.0, 0.55, 1.0), 0.65);
                if (uHighlightSlot >= 0) albedo = mix(albedo, vec3(0.0, 0.55, 1.0), 0.65 * rw[uHighlightSlot]);
                float metal = uMetal;
                float regionRough = 1.0;
                if (uRegions)
                    for (int i = 0; i < 8; i++) {
                        if (uRegion[i].y >= 0.0) metal = mix(metal, uRegion[i].y, rw[i]);
                        if (uRegion[i].z >= 0.0) regionRough = mix(regionRough, 1.0 - 0.92 * uRegion[i].z, rw[i]);
                    }
                vec3 col;
                if (uMode == 1) col = albedo;
                else if (uMode == 2) col = pow(N * 0.5 + 0.5, vec3(2.2));
                else if (uMode == 3) col = pow(vec3(fract(vUv), 0.0), vec3(2.2));
                else {
                    // Lighting: key light + cool fill + back rim light, GGX specular on each, plus an environment
                    // reflection with the split-sum BRDF approximation. Roughness comes from the NRRC map, so mods with
                    // "oil skin" (low roughness) get tight, bright highlights like in game.
                    rough = clamp(rough * uRoughMul * uRoughScale * regionRough, 0.03, 1.0);
                    float nv = max(dot(N, V), 1e-3);
                    vec3 F0 = mix(vec3(0.04), albedo, metal);
                    if (uSkin) F0 = vec3(0.028);                       // skin IOR ~1.4
                    vec3 diffuse = vec3(0.0), spec = vec3(0.0);
                    vec3 L0 = uLightDir;
                    vec3 L1 = normalize(vec3(-L0.x, 0.35, -L0.z * 0.3) + V * 0.4);   // fill from the other side
                    vec3 L2 = normalize(-V * 0.9 + vec3(0.0, 0.6, 0.0));             // rim from behind
                    vec3 Ls[3] = vec3[3](L0, L1, L2);
                    float sh = shadowFactor(normalize(vNrm));
                    if (uEye) sh = mix(1.0, sh, 0.3);
                    vec3 Cs[3] = vec3[3](vec3(1.0, 0.97, 0.92) * 2.6, vec3(0.55, 0.62, 0.75) * 0.8, vec3(0.9, 0.95, 1.0) * 1.4);
                    // Skin: light scatters under the surface, so diffuse sees a blurred normal (red the most). Mods with deeply
                    // carved muscle normal maps otherwise show hard streaks; the full normal is kept for the specular.
                    vec3 NdR = normalize(mix(Ng, N, 0.3)), NdGB = normalize(mix(Ng, N, 0.55));
                    for (int i = 0; i < 3; i++) {
                        vec3 Li = Ls[i];
                        float ndlRaw = dot(N, Li);
                        float ndl = max(ndlRaw, 0.0);
                        // Skin: wrapped diffuse with a soft warm terminator (cheap subsurface look)
                        vec3 sk = vec3(dot(NdR, Li), dot(NdGB, Li), dot(NdGB, Li));
                        vec3 d = uSkin ? max(vec3(0.0), (sk + vec3(0.45, 0.3, 0.25)) / vec3(1.45, 1.3, 1.25)) * mix(vec3(1.0, 0.72, 0.62), vec3(1.0), clamp(sk.g, 0.0, 1.0))
                                       : vec3(ndl);
                        float shade = i == 0 ? sh : 1.0;
                        diffuse += d * Cs[i] * mix(1.0, shade, uSkin ? 0.85 : 1.0);
                        if (ndl <= 0.0) continue;
                        vec3 H = normalize(Li + V);
                        float a = rough * rough, a2 = a * a;
                        float nh = max(dot(N, H), 0.0);
                        float dd = nh * nh * (a2 - 1.0) + 1.0;
                        float D = a2 / (3.14159 * dd * dd);
                        float k = a * 0.5;
                        float G = 1.0 / ((ndl * (1.0 - k) + k) * (nv * (1.0 - k) + k));
                        vec3 F = F0 + (1.0 - F0) * pow(1.0 - max(dot(H, V), 0.0), 5.0);
                        spec += D * G * 0.25 * F * ndl * Cs[i] * shade;
                    }
                    // Environment: studio-like gradient, blurred toward its average as roughness rises
                    vec3 Rv = reflect(-V, N);
                    vec3 sharpEnv = mix(vec3(0.06, 0.06, 0.07), vec3(0.85, 0.88, 0.95), smoothstep(-0.2, 0.7, Rv.y))
                                  + vec3(1.2) * pow(max(dot(Rv, L0), 0.0), 24.0);   // softbox reflection
                    vec3 env = mix(sharpEnv, vec3(0.32, 0.33, 0.36), rough);
                    vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022), c1 = vec4(1.0, 0.0425, 1.04, -0.04);
                    vec4 rr = rough * c0 + c1;
                    float a004 = min(rr.x * rr.x, exp2(-9.28 * nv)) * rr.x + rr.y;
                    vec2 AB = vec2(-1.04, 1.04) * a004 + rr.zw;
                    vec3 envSpec = env * (F0 * AB.x + AB.y);
                    vec3 ambientDiffuse = mix(vec3(0.16, 0.15, 0.15), vec3(0.42, 0.44, 0.5), N.y * 0.5 + 0.5) * uAmbient * 2.0;
                    float ao = mix(1.0, cavity, uSkin ? 0.5 * uSkinBump : 0.6);
                    col = albedo * (1.0 - metal) * (diffuse * (1.0 - uAmbient * 0.4) + ambientDiffuse) * ao
                        + (spec + envSpec) * uSpecular * uSpecMul * ao;
                    if (uSurface == 2) alpha = clamp(alpha + (F0.g * AB.x + AB.y) * 1.5 + max(spec.g, 0.0), 0.0, 1.0);   // glass edges and highlights stay visible
                    if (!uHdr) col = col / (1.0 + col * 0.35) * 1.12;   // soft shoulder instead of hard clipping (HDR path tone-maps later)
                }
                o = vec4(uHdr ? col : pow(col, vec3(1.0 / 2.2)), alpha);
            }
            """);
        _uVp = gl.GetUniformLocation(_prog, "uVP");
        _uLightDir = gl.GetUniformLocation(_prog, "uLightDir");
        _uAmbient = gl.GetUniformLocation(_prog, "uAmbient");
        _uCamPos = gl.GetUniformLocation(_prog, "uCamPos");
        _uAlphaTest = gl.GetUniformLocation(_prog, "uAlphaTest");
        _uAlphaRef = gl.GetUniformLocation(_prog, "uAlphaRef");
        _uUseNormalMap = gl.GetUniformLocation(_prog, "uUseNormalMap");
        _uMode = gl.GetUniformLocation(_prog, "uMode");
        _uHasAlbedo = gl.GetUniformLocation(_prog, "uHasAlbedo");
        _uTint = gl.GetUniformLocation(_prog, "uTint");
        _uHasTint = gl.GetUniformLocation(_prog, "uHasTint");
        _uWholeTint = gl.GetUniformLocation(_prog, "uWholeTint");
        _uSoftAlpha = gl.GetUniformLocation(_prog, "uSoftAlpha");
        _uCmaskUv1 = gl.GetUniformLocation(_prog, "uCmaskUv1");
        _uTintLayers = gl.GetUniformLocation(_prog, "uTintLayers");
        _uSkinned = gl.GetUniformLocation(_prog, "uSkinned");
        _uSurface = gl.GetUniformLocation(_prog, "uSurface");
        _uMetal = gl.GetUniformLocation(_prog, "uMetal");
        _uSpecular = gl.GetUniformLocation(_prog, "uSpecular");
        _uRoughScale = gl.GetUniformLocation(_prog, "uRoughScale");
        _uSkinBump = gl.GetUniformLocation(_prog, "uSkinBump");
        _uSkin = gl.GetUniformLocation(_prog, "uSkin");
        _uEye = gl.GetUniformLocation(_prog, "uEye");
        _uRoughMul = gl.GetUniformLocation(_prog, "uRoughMul");
        _uBaseColor = gl.GetUniformLocation(_prog, "uBaseColor");
        _uSpecMul = gl.GetUniformLocation(_prog, "uSpecMul");
        _uShadows = gl.GetUniformLocation(_prog, "uShadows");
        _uHdr = gl.GetUniformLocation(_prog, "uHdr");
        _uShadowPass = gl.GetUniformLocation(_prog, "uShadowPass");
        _uLightVP = gl.GetUniformLocation(_prog, "uLightVP");
        _uEditMode = gl.GetUniformLocation(_prog, "uEditMode");
        _uEditColor = gl.GetUniformLocation(_prog, "uEditColor");
        _uEditAmount = gl.GetUniformLocation(_prog, "uEditAmount");
        _uEditBright = gl.GetUniformLocation(_prog, "uEditBright");
        _uHighlight = gl.GetUniformLocation(_prog, "uHighlight");
        _uOpacity = gl.GetUniformLocation(_prog, "uOpacity");
        _uRegions = gl.GetUniformLocation(_prog, "uRegions");
        _uRegion = gl.GetUniformLocation(_prog, "uRegion");
        _uHighlightSlot = gl.GetUniformLocation(_prog, "uHighlightSlot");
        _uHasPaint = gl.GetUniformLocation(_prog, "uHasPaint");
        gl.UseProgram(_prog);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uAlbedo"), 0);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uNormal"), 1);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uAtos"), 2);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uCmask"), 3);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uCmask2"), 4);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uPalette"), 5);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uShadowMap"), 6);
        gl.Uniform1(gl.GetUniformLocation(_prog, "uPaint"), 7);
    }

    /// <summary>Swaps in a new model. Visibility toggles carry over by part label (they survive a reload).</summary>
    public void Apply(CpuModel model, int maxTextureSize)
    {
        foreach (var (key, t) in model.NewTextures)
            if (!_textures.ContainsKey(key))
            {
                try
                {
                    _textures[key] = t.Rgba is not null
                        ? GpuTexture.UploadRgbaWithMips(_gl, t.Tex.Width, t.Tex.Height, t.Rgba, t.Tex.Format.IsSrgb())
                        : GpuTexture.Upload(_gl, t.Tex, maxTextureSize);
                }
                catch (InvalidDataException ex)
                {
                    // A broken texture in a mod: grey instead, and say which file
                    _textures[key] = GpuTexture.Solid(_gl, 128, 128, 128, 255);
                    model.Warnings.Add($"{key}: {ex.Message}");
                }
            }

        var oldVisibility = Parts.ToDictionary(p => p.Label, p => p.Visible);
        var oldHidden = Parts.ToDictionary(p => p.Label + "|" + string.Join(",", p.Groups), p => p.HiddenGroups);
        // Body first, so shared bones take the body's bind pose
        var skeleton = new Skeleton();
        var boneMaps = new Dictionary<CpuPart, int[]>();
        foreach (var p in model.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) boneMaps[p] = skeleton.Add(p.Mesh);
        foreach (var p in model.Parts) if (p.Chain is not null) skeleton.Chains.Add(p.Chain);
        skeleton.SetDrivers(model.Parts.SelectMany(p => p.Drivers));
        skeleton.AttachSimulatedBones();
        Skeleton = skeleton;
        var newParts = model.Parts.Select(p => Build(p, oldVisibility.GetValueOrDefault(p.Label, true), boneMaps[p])).ToList();
        // Hair: same-material groups are alternatives only when they occupy the same space; otherwise they are layers
        // of one haircut (C. Viper: back hair 96 + crown 98/99)
        var hairCells = model.Parts.Zip(newParts).Where(x => x.Second.Label.StartsWith("02"))
            .ToDictionary(x => x.Second, x => GroupCells(x.First.Mesh));
        bool hatOn = false;
        foreach (var p in newParts)
        {
            if (oldHidden.TryGetValue(p.Label + "|" + string.Join(",", p.Groups), out var h)) { p.HiddenGroups = h; continue; }
            p.HiddenGroups = DefaultHiddenGroups(p, hairCells.GetValueOrDefault(p));
            hatOn |= !p.Label.StartsWith("02") && p.Draws.Any(d => d.group != 0 && !p.HiddenGroups.Contains(d.group) && HeadwearMaterial.IsMatch(d.mat.Name));
        }
        foreach (var p in newParts)
            if (p.Label.StartsWith("02") && !oldHidden.ContainsKey(p.Label + "|" + string.Join(",", p.Groups)))
                PickHairStyle(p, hatOn, hairCells.GetValueOrDefault(p));
        foreach (var p in Parts) DeletePart(p);
        Parts = newParts;

        // Delete textures the new model doesn't use
        var used = Parts.SelectMany(p => p.Draws).SelectMany(d => new[] { d.mat.AlbedoKey, d.mat.NormalKey, d.mat.AtosKey, d.mat.CmaskKey, d.mat.Cmask2Key })
                        .Where(k => k is not null).ToHashSet();
        foreach (var key in _textures.Keys.Where(k => !used.Contains(k)).ToList())
        {
            _gl.DeleteTexture(_textures[key]);
            _textures.Remove(key);
        }
    }

    /// <summary>
    /// A group with exactly the same materials and about the same triangle count as an earlier group is an alternate
    /// version of the same prop (e.g. a walkman on the thigh / in the hand): hide it.
    /// </summary>
    private static SortedSet<int> DefaultHiddenGroups(GpuPart p, Dictionary<int, HashSet<(int, int, int)>>? cells)
    {
        var hidden = new SortedSet<int>();
        var seen = new List<(int g, HashSet<string> mats, int tris)>();
        foreach (int g in p.Groups)
        {
            var draws = p.Draws.Where(d => d.group == g).ToList();
            var mats = draws.Select(d => d.mat.Name).ToHashSet();
            int tris = draws.Sum(d => d.count) / 3;
            // Group N+100 is the mirrored-side copy of group N (Cammy's front strand 20/120, Kimberly's walkman 21/121):
            // the game shows one side only, so it is hidden even though the two don't overlap in space
            if (g != 0 && seen.Any(s => s.mats.SetEquals(mats) && Math.Abs(s.tris - tris) <= 0.25 * Math.Max(s.tris, tris)
                                        && (cells is null || s.g == g - 100 || SameSpace(cells, s.g, g)))) hidden.Add(g);
            else seen.Add((g, mats, tris));
        }
        return hidden;
    }

    /// <summary>Each group's vertices bucketed into 1 cm cells.</summary>
    private static Dictionary<int, HashSet<(int, int, int)>> GroupCells(MeshData m)
    {
        var result = new Dictionary<int, HashSet<(int, int, int)>>();
        foreach (var sm in m.SubMeshes)
        {
            if (!result.TryGetValue(sm.Group, out var set)) result[sm.Group] = set = [];
            for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < m.Indices.Length; k++)
            {
                uint v = m.Indices[k];
                set.Add(((int)MathF.Floor(m.Positions[v * 3] * 100), (int)MathF.Floor(m.Positions[v * 3 + 1] * 100), (int)MathF.Floor(m.Positions[v * 3 + 2] * 100)));
            }
        }
        return result;
    }

    /// <summary>Both groups mostly lie within a cell of the other (Terry's haircuts: 71-100 %; Viper's layers: 15-35 %).</summary>
    private static bool SameSpace(Dictionary<int, HashSet<(int, int, int)>> cells, int a, int b)
    {
        if (!cells.TryGetValue(a, out var ca) || !cells.TryGetValue(b, out var cb) || ca.Count == 0 || cb.Count == 0) return false;
        static float Near(HashSet<(int, int, int)> x, HashSet<(int, int, int)> y)
        {
            int hit = 0;
            foreach (var (i, j, k) in x)
            {
                bool found = false;
                for (int di = -1; di <= 1 && !found; di++)
                    for (int dj = -1; dj <= 1 && !found; dj++)
                        for (int dk = -1; dk <= 1 && !found; dk++)
                            found = y.Contains((i + di, j + dj, k + dk));
                if (found) hit++;
            }
            return hit / (float)x.Count;
        }
        return MathF.Min(Near(ca, cb), Near(cb, ca)) >= 0.6f;
    }

    private static readonly System.Text.RegularExpressions.Regex HeadwearMaterial =
        new(@"cap|hat|helmet|hood|bandana", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex OnStateMaterial =
        new(@"(?<![A-Za-z])On(?=[A-Z_]|$)", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex OffStateMaterial =
        new(@"(?<![A-Za-z])Off(?=[A-Z_]|$)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A hair mesh can hold several haircuts made of the same materials (Terry: one short enough to sit under his cap,
    /// one without the cap), or paired On/Off state haircuts (Yasmine: battle On vs select/win Off). Only one is worn:
    /// the On state over Off, and among same-material styles the smallest when headwear is shown, otherwise the fullest.
    /// </summary>
    private static void PickHairStyle(GpuPart p, bool hatOn, Dictionary<int, HashSet<(int, int, int)>>? cells)
    {
        var styles = p.Groups.Where(g => g != 0 && !p.HiddenGroups.Contains(g))
            .Select(g => (g, mats: p.Draws.Where(d => d.group == g).Select(d => d.mat.Name).ToHashSet(), tris: p.Draws.Where(d => d.group == g).Sum(d => d.count) / 3))
            .ToList();
        bool hasOnState = styles.Any(x => x.mats.Count > 0 && x.mats.All(m => OnStateMaterial.IsMatch(m)));
        if (hasOnState)
            foreach (var x in styles)
                if (x.mats.Count > 0 && x.mats.All(m => OffStateMaterial.IsMatch(m)))
                    p.HiddenGroups.Add(x.g);
        foreach (var same in styles.Where(x => !p.HiddenGroups.Contains(x.g)).GroupBy(x => string.Join("|", x.mats.Order())).Where(x => x.Count() > 1))
        {
            // Split into sets of groups sharing the same space; each set is one choice
            var left = same.ToList();
            while (left.Count > 0)
            {
                var set = left.Where(x => x.g == left[0].g || cells is null || SameSpace(cells, left[0].g, x.g)).ToList();
                left.RemoveAll(set.Contains);
                if (set.Count < 2) continue;
                int keep = (hatOn ? set.MinBy(x => x.tris) : set.MaxBy(x => x.tris)).g;
                foreach (var x in set) if (x.g != keep) p.HiddenGroups.Add(x.g);
            }
        }
    }

    private static float[] VertexData(MeshData m, int n, float[] pos)
    {
        var verts = new float[n * FloatsPerVertex];
        for (int v = 0; v < n; v++)
        {
            int o = v * FloatsPerVertex;
            verts[o] = pos[v * 3]; verts[o + 1] = pos[v * 3 + 1]; verts[o + 2] = pos[v * 3 + 2];
            verts[o + 3] = m.Normals[v * 3]; verts[o + 4] = m.Normals[v * 3 + 1]; verts[o + 5] = m.Normals[v * 3 + 2];
            verts[o + 6] = m.Tangents[v * 4]; verts[o + 7] = m.Tangents[v * 4 + 1]; verts[o + 8] = m.Tangents[v * 4 + 2]; verts[o + 9] = m.Tangents[v * 4 + 3];
            verts[o + 10] = m.Uv0[v * 2]; verts[o + 11] = m.Uv0[v * 2 + 1];
            var uv1 = m.Uv1 ?? m.Uv0;
            verts[o + 24] = uv1[v * 2]; verts[o + 25] = uv1[v * 2 + 1];
            if (m.BoneIndices is not null && m.BoneWeights is not null)
                for (int k = 0; k < 6; k++)
                {
                    verts[o + 12 + k] = m.BoneIndices[v * 6 + k];
                    verts[o + 18 + k] = m.BoneWeights[v * 6 + k];
                }
        }
        return verts;
    }

    /// <summary>Uploads the part's vertices again with <see cref="GpuPart.ShapedPositions"/> (or its own positions).</summary>
    public void UploadPositions(GpuPart part)
    {
        var verts = VertexData(part.Mesh, part.UploadedVertices, part.Positions);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, part.Vbo);
        fixed (float* p = verts) _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(verts.Length * 4), p);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    private GpuPart Build(CpuPart part, bool visible, int[] boneMap)
    {
        var m = part.Mesh;
        // Upload only the vertices LOD0 uses (lower LODs follow in the same buffer)
        uint maxIndex = m.Indices.Length > 0 ? m.Indices.Max() : 0;
        int n = (int)Math.Min(maxIndex + 1, (uint)m.VertexCount);

        var verts = VertexData(m, n, m.Positions);

        // Palette slot j = weighted bone j; vertices index these slots
        var palette = Array.Empty<(int, Matrix4x4)>();
        if (m.BoneIndices is not null && m.Bones.Count > 0)
            palette = m.WeightedBoneMap.Select(b => b < boneMap.Length ? (boneMap[b], m.Bones[b].InverseBind) : (0, Matrix4x4.Identity)).ToArray();

        var gp = new GpuPart
        {
            Label = part.Label,
            Location = part.Location,
            MeshPath = part.MeshPath,
            Mesh = m,
            Visible = visible,
            Triangles = m.Indices.Length / 3,
            Palette = palette,
            UploadedVertices = n,
            Draws = m.SubMeshes.Select(s => (s.IndexStart, s.IndexCount,
                part.Materials.ElementAtOrDefault(s.MaterialIndex) ?? new CpuMaterial("?", null, null, null, true, false, 0.5f), s.Group)).ToList(),
        };

        gp.Vao = _gl.GenVertexArray();
        _gl.BindVertexArray(gp.Vao);
        gp.Vbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, gp.Vbo);
        fixed (float* p = verts) _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(verts.Length * 4), p, BufferUsageARB.StaticDraw);
        gp.Ebo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, gp.Ebo);
        fixed (uint* p = m.Indices) _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(m.Indices.Length * 4), p, BufferUsageARB.StaticDraw);

        uint stride = FloatsPerVertex * 4;
        _gl.EnableVertexAttribArray(0); _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1); _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)12);
        _gl.EnableVertexAttribArray(2); _gl.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, stride, (void*)24);
        _gl.EnableVertexAttribArray(3); _gl.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, stride, (void*)40);
        for (uint a = 0; a < 4; a++)
        {
            _gl.EnableVertexAttribArray(4 + a);
            _gl.VertexAttribPointer(4 + a, 3, VertexAttribPointerType.Float, false, stride, (void*)(48 + a * 12));
        }
        _gl.EnableVertexAttribArray(8); _gl.VertexAttribPointer(8, 2, VertexAttribPointerType.Float, false, stride, (void*)96);
        _gl.BindVertexArray(0);

        if (palette.Length > 0)
        {
            gp.PaletteTex = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, gp.PaletteTex);
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba32f, (uint)(palette.Length * 4), 1, 0, PixelFormat.Rgba, PixelType.Float, null);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            _gl.BindTexture(TextureTarget.Texture2D, 0);
        }
        return gp;
    }

    /// <summary>
    /// Renders the key light's depth map (call before <see cref="Draw"/> with shadows on). Restores the framebuffer
    /// and viewport given by the caller.
    /// </summary>
    public void RenderShadowMap(Matrix4x4 lightViewProj, int size, uint restoreFbo, int restoreW, int restoreH)
    {
        if (Parts.Count == 0 || Suppressed) return;
        if (_shadowSize != size)
        {
            if (_shadowFbo != 0) { _gl.DeleteFramebuffer(_shadowFbo); _gl.DeleteTexture(_shadowTex); }
            _shadowSize = size;
            _shadowTex = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, _shadowTex);
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent24, (uint)size, (uint)size, 0, PixelFormat.DepthComponent, PixelType.UnsignedInt, null);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _shadowFbo = _gl.GenFramebuffer();
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFbo);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, _shadowTex, 0);
            _gl.DrawBuffer(DrawBufferMode.None);
            _gl.ReadBuffer(ReadBufferMode.None);
        }
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFbo);
        _gl.Viewport(0, 0, (uint)size, (uint)size);
        _gl.Clear(ClearBufferMask.DepthBufferBit);
        _gl.Enable(EnableCap.DepthTest);
        _gl.Enable(EnableCap.PolygonOffsetFill);
        _gl.PolygonOffset(1.5f, 3f);
        _gl.UseProgram(_prog);
        _gl.Uniform1(_uShadowPass, 1);
        _gl.Uniform1(_uShadows, 0);
        _gl.UniformMatrix4(_uVp, 1, false, (float*)&lightViewProj);
        _gl.Uniform1(_uMode, 1);
        DrawParts(useColors: false, normalMap: false, wireframe: false, shadowPass: true);
        _gl.Uniform1(_uShadowPass, 0);
        _gl.Disable(EnableCap.PolygonOffsetFill);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, restoreFbo);
        _gl.Viewport(0, 0, (uint)restoreW, (uint)restoreH);
    }

    public void Draw(Matrix4x4 viewProj, Vector3 camPos, Vector3 lightDir, float ambient, bool wireframe, bool normalMap, ViewMode mode,
        bool useColors = true, float specular = 1f, float roughScale = 1f, Matrix4x4? lightViewProj = null, bool hdr = false, float skinBump = 0.5f)
    {
        if (Parts.Count == 0 || Suppressed) return;
        _gl.UseProgram(_prog);
        _gl.Uniform1(_uHdr, hdr ? 1 : 0);
        _gl.Uniform1(_uShadowPass, 0);
        bool shadows = lightViewProj is not null && _shadowTex != 0 && mode == ViewMode.Lit;
        _gl.Uniform1(_uShadows, shadows ? 1 : 0);
        if (shadows)
        {
            var lvp = lightViewProj!.Value;
            _gl.UniformMatrix4(_uLightVP, 1, false, (float*)&lvp);
            _gl.ActiveTexture(TextureUnit.Texture6);
            _gl.BindTexture(TextureTarget.Texture2D, _shadowTex);
        }
        _gl.UniformMatrix4(_uVp, 1, false, (float*)&viewProj);
        _gl.Uniform3(_uLightDir, lightDir.X, lightDir.Y, lightDir.Z);
        _gl.Uniform3(_uCamPos, camPos.X, camPos.Y, camPos.Z);
        _gl.Uniform1(_uAmbient, ambient);
        _gl.Uniform1(_uMode, (int)mode);
        _gl.Uniform1(_uSpecular, specular);
        _gl.Uniform1(_uRoughScale, roughScale);
        _gl.Uniform1(_uSkinBump, Math.Clamp(skinBump, 0f, 1f));
        _gl.Disable(EnableCap.CullFace);   // winding varies between meshes, so draw both sides in the preview
        DrawParts(useColors, normalMap, wireframe, shadowPass: false);
    }

    private void DrawParts(bool useColors, bool normalMap, bool wireframe, bool shadowPass)
    {
        _gl.Disable(EnableCap.CullFace);
        if (wireframe) _gl.PolygonMode(GLEnum.FrontAndBack, GLEnum.Line);

        foreach (var part in Parts)
        {
            if (!part.Visible) continue;
            bool skinned = UploadPalette(part);
            _gl.Uniform1(_uSkinned, skinned ? 1 : 0);
            _gl.BindVertexArray(part.Vao);
            foreach (var (start, count, mat, group) in part.Draws)
            {
                if (mat.Hidden || part.HiddenGroups.Contains(group)) continue;
                Bind(0, mat.AlbedoKey, _white);
                Bind(1, mat.NormalKey, _flatNormal);
                Bind(2, mat.AtosKey, _white);
                Bind(3, mat.CmaskKey, _black);
                Bind(4, mat.Cmask2Key, _black);
                bool tint = useColors && mat.Tint is not null;
                _gl.Uniform1(_uHasTint, tint ? 1 : 0);
                _gl.Uniform1(_uWholeTint, mat.WholeTint ? 1 : 0);
                _gl.Uniform1(_uCmaskUv1, mat.CmaskUv1 ? 1 : 0);
                _gl.Uniform1(_uTintLayers, mat.TintLayers ? 1 : 0);
                if (tint)
                    fixed (Vector4* t = mat.Tint) _gl.Uniform4(_uTint, 8, (float*)t);
                _gl.Uniform1(_uHasAlbedo, mat.AlbedoKey is not null ? 1 : 0);
                _gl.Uniform1(_uUseNormalMap, normalMap && mat.NormalKey is not null ? 1 : 0);
                bool alphaTest = (mat.AlphaTest && mat.AtosKey is not null || mat.Surface != SurfaceKind.Opaque) && !wireframe;
                _gl.Uniform1(_uSurface, (int)mat.Surface);
                string editKey = MaterialEditStore.MaterialKey(part.Label, mat.Name);
                var edit = Edits is not null && Edits.TryGetValue(editKey, out var ed) && ed.Enabled ? ed : null;
                // A loaded export of ours: its old edits are in its textures, and edits are stored per mod fingerprint, so
                // the edits found here are new ones made on top of the exported colors
                float opacity = edit is null ? 1 : Math.Clamp(edit.Opacity, 0, 1);
                _gl.Uniform1(_uEditMode, edit is null ? -1 : (int)edit.Mode);
                if (edit is not null)
                {
                    var ec = edit.Mode == EditMode.Hue ? new Vector3(edit.Hue / 360f, edit.Saturation, 0) : edit.Linear;
                    _gl.Uniform3(_uEditColor, ec.X, ec.Y, ec.Z);
                    _gl.Uniform1(_uEditAmount, Math.Clamp(edit.Amount, 0, 1));
                    _gl.Uniform1(_uEditBright, edit.Brightness);
                }
                bool slotHighlight = Highlight == editKey && HighlightSlot is >= 0 and < 8;
                _gl.Uniform1(_uHighlight, Highlight == editKey && !slotHighlight ? 1 : 0);
                _gl.Uniform1(_uHighlightSlot, slotHighlight ? HighlightSlot : -1);
                uint paintTex = 0;
                bool painted = !shadowPass && PaintTextures.TryGetValue(editKey, out paintTex);
                _gl.Uniform1(_uHasPaint, painted ? 1 : 0);
                if (painted)
                {
                    _gl.ActiveTexture(TextureUnit.Texture7);
                    _gl.BindTexture(TextureTarget.Texture2D, paintTex);
                }
                bool regions = edit is not null && edit.HasRegions && !wireframe;
                _gl.Uniform1(_uRegions, regions ? 1 : 0);
                if (regions)
                {
                    for (int s = 0; s < 8; s++)
                    {
                        var rl = edit!.Regions!.GetValueOrDefault(s);
                        _regionScratch[s * 4] = rl is null ? 1 : Math.Clamp(rl.Opacity, 0, 1);
                        _regionScratch[s * 4 + 1] = rl?.Metallic is float rm ? 0.55f * Math.Clamp(rm, 0, 1) : -1;   // the material's metal preview scale
                        _regionScratch[s * 4 + 2] = rl?.Gloss is float rg ? Math.Clamp(rg, 0, 1) : -1;
                        _regionScratch[s * 4 + 3] = 0;
                    }
                    fixed (float* rp = _regionScratch) _gl.Uniform4(_uRegion, 8, rp);
                }
                // Edited metal: at most about half. The preview lighting has no detailed environment to reflect, so full
                // metal loses its diffuse color and reads as black instead of gold
                _gl.Uniform1(_uMetal, edit?.Metallic is float em ? 0.55f * Math.Clamp(em, 0, 1) : mat.Metallic);
                _gl.Uniform1(_uSkin, mat.Skin ? 1 : 0);
                _gl.Uniform1(_uEye, mat.Eye ? 1 : 0);
                // Gloss 1 = smooth as a mirror; the roughness map's detail is kept by scaling it
                float roughMul = mat.RoughnessMul;
                if (mat.Skin && Edits is not null && Edits.TryGetValue(MaterialEditStore.SkinKey, out var skinEdit) && skinEdit.Enabled)
                    roughMul = ModelLoader.SkinRoughnessMul(mat.Detail * Math.Min(1, skinEdit.SkinRoughness), skinEdit.SkinRoughness, skinEdit.Sweat);
                _gl.Uniform1(_uRoughMul, edit?.Gloss is float gloss ? roughMul * (1 - 0.92f * Math.Clamp(gloss, 0, 1)) : roughMul);
                var bc = mat.BaseColor ?? Vector3.One;
                _gl.Uniform3(_uBaseColor, bc.X, bc.Y, bc.Z);
                _gl.Uniform1(_uSpecMul, mat.SpecMul);
                _gl.Uniform1(_uAlphaTest, alphaTest ? 1 : 0);
                _gl.Uniform1(_uOpacity, wireframe ? 1 : opacity);
                if (shadowPass && mat.Surface == SurfaceKind.Glass) continue;   // clear glass casts no shadow
                if ((alphaTest || (opacity < 1 || regions) && !wireframe) && !shadowPass) _gl.Enable(EnableCap.SampleAlphaToCoverage); else _gl.Disable(EnableCap.SampleAlphaToCoverage);
                _gl.Uniform1(_uAlphaRef, mat.AlphaRef);
                _gl.Uniform1(_uSoftAlpha, mat.SoftAlpha ? 1 : 0);
                _gl.DrawElements(PrimitiveType.Triangles, (uint)count, DrawElementsType.UnsignedInt, (void*)(start * 4L));
            }
        }

        if (wireframe) _gl.PolygonMode(GLEnum.FrontAndBack, GLEnum.Fill);
        _gl.Disable(EnableCap.SampleAlphaToCoverage);
        _gl.BindVertexArray(0);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    /// <summary>Uploads the part's triangles again with its <see cref="GpuPart.Erased"/> ones collapsed to a point.</summary>
    public void UploadErased(GpuPart part)
    {
        var src = part.Mesh.Indices;
        var idx = part.Erased.Count == 0 ? src : (uint[])src.Clone();
        foreach (int t in part.Erased)
            if (t * 3 + 2 < idx.Length) { idx[t * 3 + 1] = idx[t * 3]; idx[t * 3 + 2] = idx[t * 3]; }
        // the element buffer belongs to the part's vertex array, so it's bound through it
        _gl.BindVertexArray(part.Vao);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, part.Ebo);
        fixed (uint* p = idx) _gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)(idx.Length * 4), p);
        _gl.BindVertexArray(0);
    }


    /// <summary>The part's skin matrices for the current pose (CPU copy of what the shader gets), or null when unskinned.</summary>
    public Matrix4x4[]? SkinMatrices(GpuPart part)
    {
        if (part.PaletteTex == 0 || Skeleton.IsEmpty || part.Palette.Length == 0) return null;
        var world = Skeleton.World;
        var r = new Matrix4x4[part.Palette.Length];
        for (int j = 0; j < r.Length; j++)
        {
            var (bone, inv) = part.Palette[j];
            r[j] = bone < world.Length ? inv * world[bone] : Matrix4x4.Identity;
        }
        return r;
    }

    /// <summary>Skin matrices for the current skeleton pose: inverseBind * world, one per weighted bone.</summary>

    private bool UploadPalette(GpuPart part)
    {
        if (part.PaletteTex == 0 || Skeleton.IsEmpty) return false;
        int n = part.Palette.Length;
        if (_paletteScratch.Length < n * 16) _paletteScratch = new float[n * 16];
        var world = Skeleton.World;
        for (int j = 0; j < n; j++)
        {
            var (bone, inv) = part.Palette[j];
            var m = bone < world.Length ? inv * world[bone] : Matrix4x4.Identity;
            int o = j * 16;
            _paletteScratch[o] = m.M11; _paletteScratch[o + 1] = m.M12; _paletteScratch[o + 2] = m.M13; _paletteScratch[o + 3] = m.M14;
            _paletteScratch[o + 4] = m.M21; _paletteScratch[o + 5] = m.M22; _paletteScratch[o + 6] = m.M23; _paletteScratch[o + 7] = m.M24;
            _paletteScratch[o + 8] = m.M31; _paletteScratch[o + 9] = m.M32; _paletteScratch[o + 10] = m.M33; _paletteScratch[o + 11] = m.M34;
            _paletteScratch[o + 12] = m.M41; _paletteScratch[o + 13] = m.M42; _paletteScratch[o + 14] = m.M43; _paletteScratch[o + 15] = m.M44;
        }
        _gl.ActiveTexture(TextureUnit.Texture5);
        _gl.BindTexture(TextureTarget.Texture2D, part.PaletteTex);
        fixed (float* p = _paletteScratch)
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (uint)(n * 4), 1, PixelFormat.Rgba, PixelType.Float, p);
        return true;
    }

    private void Bind(int unit, string? key, uint fallback)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + unit);
        _gl.BindTexture(TextureTarget.Texture2D, key is not null && _textures.TryGetValue(key, out var h) ? h : fallback);
    }

    private void DeletePart(GpuPart p)
    {
        _gl.DeleteBuffer(p.Vbo); _gl.DeleteBuffer(p.Ebo); _gl.DeleteVertexArray(p.Vao);
        if (p.PaletteTex != 0) _gl.DeleteTexture(p.PaletteTex);
    }

    public void Clear()
    {
        foreach (var p in Parts) DeletePart(p);
        Parts = [];
        Skeleton = new();
        foreach (var h in _textures.Values) _gl.DeleteTexture(h);
        _textures.Clear();
    }

    public void Dispose()
    {
        Clear();
        _gl.DeleteTexture(_white); _gl.DeleteTexture(_flatNormal); _gl.DeleteTexture(_black);
        _gl.DeleteProgram(_prog);
        if (_shadowFbo != 0) { _gl.DeleteFramebuffer(_shadowFbo); _gl.DeleteTexture(_shadowTex); }
    }
}
