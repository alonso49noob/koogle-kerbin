using System;
using System.Collections.Generic;
using System.Diagnostics;
using KerbinMaps.Core;
using KerbinMaps.Gfx;

namespace KerbinMaps.Views
{
    public sealed class GlobePin
    {
        public double Lat, Lon, R = 1;
        public string Name;
        public ColorF Color = ColorF.Hex("#4ea3ff");
        public bool Vessel, Hidden;
        public object Tag;
        internal double Sx, Sy;
        internal bool OnScreen;
    }

    public sealed class OrbitRing
    {
        public IReadOnlyList<TrackPoint> Points;
        public ColorF Color;
        public float Alpha = 0.5f;
    }

    /* How the camera is placed: orbiting the planet, orbiting a vessel (the focus moves from
       Kerbin's center to the vessel) or standing on the surface looking at the sky. */
    public enum CamMode { Planet, Focus, Sky, Free }

    /* 3D view: Kerbin as a textured sphere. Same shaders as the WebGL2 version, ported to
       OpenGL 3.3, with the camera generalized to the three modes. */
    public sealed partial class GlobeView : IDisposable
    {
        const double R2D = 180 / Math.PI, D2R = Math.PI / 180;

        // camera around the planet
        public double CamLat = 0, CamLon = -74.5, CamDist = 3.2;
        public double CamHeading;                 // heading looked at when going down (tilted), degrees
        // camera around a vessel: heading and elevation it's viewed from
        public double[] FocusTarget = { 0, 0, 1.1 };
        public double FocusAz, FocusEl = 25, FocusDist = 0.25;
        // model of the focused vessel, if it could be assembled from KSP parts
        public Ksp.AssembledVessel FocusModel;
        public object FocusTag;
        public double FocusMinDist = 0.0003;
        VesselModelRenderer modelRenderer;

        public bool Light = true, Atmosphere = true;

        /* Longitude of the subsolar point (the window sets it with the time on the bar). */
        public double SunLat, SunLon = -90;
        public double SunAngularRadius = 0.0192;          // rad, seen from the body
        public double[] SunDir => Sph(SunLat, SunLon, 1);

        /* How much Sun reaches a point (in radii): 0 inside the planet's shadow, with a short
           penumbra the thickness of the atmosphere. */
        public double SunlightAt(double[] p)
        {
            var s = SunDir;
            double along = Dot(p, s);
            if (along >= 0) return 1;
            double perp = Math.Sqrt(Math.Max(0, Dot(p, p) - along * along));
            double k = Math.Clamp((perp - 1) / (Math.Max(Body.Atmosphere, 2000) / Body.Radius), 0, 1);
            return k * k * (3 - 2 * k);
        }
        public double Relief, BiomeAmt, ColorOff, BiomeOff, HeightOff;
        public double HMin = HeightRange.Min, HMax = HeightRange.Max;
        public Texture ColorTex, BiomeTex, HeightTex;
        public Texture ScanTex;                   // SCANsat coverage (360x180, unfiltered)
        public double ScanAmt;
        public double AltMin, AltMax, AltAmt;     // altimetry filter
        public double MinDist = 1.0, MaxDist = 12, SceneR = 1.2;
        /* Below this radius the planet view is painted like flight: the ray-traced ground, with
           its close-up textures, the scatters and the buildings. */
        public const double RadioCerca = 1.1;
        const double RangoMinimoM = 150;          // the closest to the ground the wheel goes
        public int W = 1, H = 1;
        public float S = 1;
        public readonly List<GlobePin> Pins = new();

        public CamMode Mode { get; private set; } = CamMode.Planet;

        ShaderProgram prog, atmProg, lineProg, cloudProg;
        uint vao, posBuf, uvBuf, idxBuf;
        int count;
        readonly float[] proj = new float[16], view = new float[16];

        sealed class LineBuf { public uint Vao, Buf; public int N; }
        LineBuf trackG, trackS, orbits, rutas;
        bool trackSpace;
        readonly List<(int off, int n, ColorF c)> orbitSegs = new(), rutaSegs = new();
        double orbitShift;

        // columns of the ground mesh (half as many rows)
        const int MallaCols = 192;

        // last frame's camera, for picking
        double[] eyeL = { 0, 0, 3.2 }, fwdL = { 0, 0, -1 }, upL = { 0, 1, 0 };
        double fovL = 45;

        // smooth transition between modes
        struct Cam { public double[] Eye, Target, Up; public double Fov; }
        Cam trans0;
        long transStart;
        bool transActive;
        const double TransDur = 0.6;

        public bool Animating => transActive;

        /* ---------------------------------------------------------------- shaders */

        const string VS = @"#version 330 core
in vec3 aPos;
in vec2 aUv;
uniform mat4 uProj, uView;
uniform sampler2D uHeight;
uniform vec2 uHeightSize;
uniform float uRelief, uHeightOff, uHMin, uHMax, uRadius, uScale;
out vec2 vUv;
out vec3 vNormal;
out vec3 vDir;
out vec3 vWorld;
const float PI = 3.14159265;

vec3 dirOf(vec2 uv) {
  float lat = (0.5 - uv.y) * PI;
  float lon = (uv.x - 0.5) * 2.0 * PI;
  return vec3(cos(lat) * sin(lon), sin(lat), cos(lat) * cos(lon));
}

float dispAt(vec2 uv) {
  float lum = dot(texture(uHeight, vec2(fract(uv.x + uHeightOff), uv.y)).rgb, vec3(0.2126, 0.7152, 0.0722));
  return ((uHMin + lum * (uHMax - uHMin)) / uRadius) * uRelief;
}

void main() {
  vUv = aUv;
  vDir = aPos;
  float r = uScale;
  if (uRelief > 0.0) {
    r += dispAt(aUv);
    /* The normal comes from the displaced terrain: with the sphere's, the light doesn't notice
       there are mountains. */
    vec2 e = 2.0 / uHeightSize;
    vec2 uu = aUv + vec2(e.x, 0.0);
    vec2 vv = aUv + vec2(0.0, e.y);
    vec3 pc = dirOf(aUv) * r;
    vec3 pu = dirOf(uu) * (uScale + dispAt(uu));
    vec3 pv = dirOf(vv) * (uScale + dispAt(vv));
    vec3 n = normalize(cross(pu - pc, pv - pc));
    vNormal = dot(n, aPos) < 0.0 ? -n : n;
  } else {
    vNormal = aPos;
  }
  vWorld = aPos * r;
  gl_Position = uProj * uView * vec4(vWorld, 1.0);
}";

        const string FS = Header + AtmosphereGlsl + AguaGlsl + FaccionesGlsl.Codigo + @"
uniform int uFacConMar;
in vec2 vUv;
in vec3 vNormal;
in vec3 vDir;
in vec3 vWorld;
uniform sampler2D uColor, uBiome, uHeight, uScan;
uniform float uColorOff, uBiomeOff, uBiomeAmt, uHeightOff, uHMin, uHMax, uRadius, uBump, uScanAmt;
uniform float uAltMin, uAltMax, uAltAmt;
uniform vec2 uHeightSize;
uniform int uHasColor, uHasBiome, uHasHeight, uHasScan, uLit;
uniform vec3 uLightDir, uCamPos, uTint;
out vec4 frag;

/* With fract() u wraps, but that blows up the derivatives at the seam and the mipmap picks the
   blurriest level. Passing the unwrapped derivatives avoids it. */
vec3 shifted(sampler2D t, float off) {
  return textureGrad(t, vec2(fract(vUv.x + off), vUv.y), dFdx(vUv), dFdy(vUv)).rgb;
}


/* Altimetry palette, in SCANsat's style: blue at the bottom, green on the plains, yellow and
   brown higher up and white on the peaks. */
vec3 altPalette(float t) {
  t = clamp(t, 0.0, 1.0);
  vec3 c0 = vec3(0.13, 0.25, 0.55), c1 = vec3(0.10, 0.55, 0.62), c2 = vec3(0.25, 0.62, 0.29);
  vec3 c3 = vec3(0.85, 0.79, 0.35), c4 = vec3(0.68, 0.36, 0.20), c5 = vec3(0.96, 0.96, 0.98);
  float s = t * 5.0;
  if (s < 1.0) return mix(c0, c1, s);
  if (s < 2.0) return mix(c1, c2, s - 1.0);
  if (s < 3.0) return mix(c2, c3, s - 2.0);
  if (s < 4.0) return mix(c3, c4, s - 3.0);
  return mix(c4, c5, s - 4.0);
}

/* The same height interpolated between the four neighboring texels (the map is uploaded
   unfiltered): to tint the sea by depth without the texel squares showing. */
float heightSuave(vec2 uv) {
  vec2 t = uv * uHeightSize - 0.5;
  ivec2 i = ivec2(floor(t));
  vec2 f = fract(t);
  f = f * f * (3.0 - 2.0 * f);
  ivec2 sz = ivec2(uHeightSize);
  float g[4];
  for (int k = 0; k < 4; k++) {
    ivec2 p = i + ivec2(k & 1, k >> 1);
    p.x = (p.x % sz.x + sz.x) % sz.x;
    p.y = clamp(p.y, 0, sz.y - 1);
    g[k] = dot(texelFetch(uHeight, p, 0).rgb, vec3(0.2126, 0.7152, 0.0722));
  }
  return uHMin + mix(mix(g[0], g[1], f.x), mix(g[2], g[3], f.x), f.y) * (uHMax - uHMin);
}

// altitude in meters according to the height map's calibration
float heightAt(vec2 uv) {
  float lum = dot(textureGrad(uHeight, uv, dFdx(vUv), dFdy(vUv)).rgb, vec3(0.2126, 0.7152, 0.0722));
  return uHMin + lum * (uHMax - uHMin);
}

void main() {
  // what a pixel measures in political map cells (here, before any branch)
  float facPx = length(fwidth(vUv * uFacSize)) * 0.7071;
  vec3 base = uTint;                       // without a map, the body's color
  if (uHasColor != 0) base = shifted(uColor, uColorOff);
  vec3 ground = base;
  if (uHasBiome != 0 && uBiomeAmt > 0.0) base = mix(base, shifted(uBiome, uBiomeOff), uBiomeAmt);
  // altimetry filter: outside the band the terrain is dimmed, inside it uses the palette
  if (uAltAmt > 0.0 && uHasHeight != 0) {
    float altf = heightAt(vec2(fract(vUv.x + uHeightOff), vUv.y));
    if (altf < uAltMin || altf > uAltMax) base = mix(base, vec3(0.03, 0.04, 0.06), 0.78);
    else base = mix(base, altPalette((altf - uAltMin) / max(1.0, uAltMax - uAltMin)), uAltAmt);
    ground = base;
  }
  // what the save hasn't scanned with SCANsat, covered (the texture already carries the alpha)
  if (uHasScan != 0 && uScanAmt > 0.0) {
    vec4 sc = texture(uScan, vec2(fract(vUv.x), vUv.y));
    base = mix(base, sc.rgb, sc.a * uScanAmt);
    ground = mix(ground, sc.rgb, sc.a * uScanAmt);
  }
  // the political map, clipped at the coast (the color map's, which is the one seen here)
  vec4 fac = vec4(0.0);
  if (uFacOn != 0) {
    float tierraF = 1.0;
    if (uFacConMar != 0) {
      if (uHasColor != 0) tierraF = 1.0 - smoothstep(0.03, 0.08, ground.b - max(ground.r, ground.g));
      else if (uHasHeight != 0) tierraF = smoothstep(-10.0, 10.0, heightSuave(vec2(fract(vUv.x + uHeightOff), vUv.y)));
    }
    fac = faccionEn(vUv, facPx) * tierraF;
  }
  if (uLit == 0) { frag = vec4(base * (1.0 - fac.a) + fac.rgb, 1.0); return; }

  vec3 up = normalize(vDir);
  vec3 n = up;
  float water = 0.0;
  // the sea by color (blue dominating over red and green), which has more resolution than the heights
  if (uHasColor != 0) water = smoothstep(0.03, 0.08, ground.b - max(ground.r, ground.g));
  if (uHasHeight != 0) {
    /* Per-pixel relief: the height map's slope tilts the normal, with more detail than the
       mesh. It's measured over a texel and a half because an 8-bit map steps one-texel slopes.
       On water the surface stays smooth. */
    vec2 uvh = vec2(fract(vUv.x + uHeightOff), vUv.y);
    vec2 e = 1.5 / uHeightSize;
    if (uHasColor == 0) water = 1.0 - smoothstep(-20.0, 20.0, heightAt(uvh));
    float hE = heightAt(uvh + vec2(e.x, 0.0)), hW = heightAt(uvh - vec2(e.x, 0.0));
    float hN = heightAt(uvh - vec2(0.0, e.y)), hS = heightAt(uvh + vec2(0.0, e.y));
    float cosLat = max(sqrt(1.0 - up.y * up.y), 0.05);
    float sx = (hE - hW) / (uRadius * cosLat * 4.0 * PI * e.x);
    float sy = (hN - hS) / (uRadius * 2.0 * PI * e.y);
    vec3 east = normalize(vec3(up.z, 0.0, -up.x) + vec3(1e-6, 0.0, 0.0));
    vec3 north = cross(up, east);
    n = normalize(up - uBump * (sx * east + sy * north) * (1.0 - water));
  }

  vec3 v = normalize(uCamPos - vWorld);
  vec3 L = shadeGround(vWorld, n, v, uLightDir, pow(base, vec3(2.2)), 0.0);
  /* The sea, as in flight (see GlobeView.Agua): the bottom shows where it's shallow, so the
     shelf next to the coast comes out turquoise and the open sea with its color; and the sun
     glint with the waves' roughness, which from here can't be seen one by one. */
  if (water > 0.0) {
    float prof = 300.0;
    if (uHasHeight != 0) {
      // averaged over a texel and a half: the map is 8-bit and the bottom comes out stepped (see profColor)
      vec2 uvh = vec2(fract(vUv.x + uHeightOff), vUv.y), e = 1.5 / uHeightSize;
      prof = max(-(heightSuave(uvh) + heightSuave(uvh + vec2(e.x, 0.0)) + heightSuave(uvh - vec2(e.x, 0.0))
                 + heightSuave(uvh + vec2(0.0, e.y)) + heightSuave(uvh - vec2(0.0, e.y))) * 0.2, 0.0);
    }
    vec3 W = aLuz(vWorld, up, v, uLightDir, base, prof, uOlaSigmaTotal * aViento(up), vec3(-1.0), 0.0);
    L = mix(L, W, water);
  }
  if (uAtmos != 0) {
    // aerial perspective: the air between the camera and the ground adds haze and eats contrast
    vec3 d = -v;
    vec2 ta = raySphere(uCamPos, d, ATM_TOP);
    float t0 = max(ta.x, 0.0), t1 = min(length(uCamPos - vWorld), ta.y);
    if (t1 > t0) {
      vec3 tr;
      vec3 ins = inscatter(uCamPos, d, t0, t1, uLightDir, muestraAire(gl_FragCoord.xy), tr);
      L = L * tr + ins;
    }
  }
  // at night the territories dim somewhat, but stay readable
  float dia = mix(0.45, 1.0, smoothstep(-0.12, 0.2, dot(up, uLightDir)));
  frag = vec4(toneMap(L) * (1.0 - fac.a) + fac.rgb * dia, 1.0);
}";

        /* The layer of air over space: only the rays that don't hit the planet (those that do
           already carry their haze in the ground shader). Two outputs: the light that's added
           and the transmittance that multiplies what's behind, so a bright sky hides the stars. */
        const string AtmFS = Header + AtmosphereGlsl + @"
in vec3 vNormal;
in vec3 vWorld;
in vec2 vUv;
uniform vec3 uCamPos, uLightDir;
uniform float uAtmScale;
uniform float uHueco;                   // how far below the sphere the ground mesh can be, in radii
uniform int uLit;
layout(location = 0, index = 0) out vec4 frag;
layout(location = 0, index = 1) out vec4 fragTrans;
void main() {
  vec3 n = normalize(vNormal);
  if (uLit == 0) {
    // without day and night: a halo seen at grazing angles
    vec3 viewDir = normalize(uCamPos - n * uAtmScale);
    float f = pow(1.0 - abs(dot(n, viewDir)), 3.0);
    frag = vec4(vec3(0.36, 0.60, 1.0) * f * 0.9, 1.0);
    fragTrans = vec4(1.0);
    return;
  }
  // from the mesh point and not from its normal: at the shell's own silhouette, with antialiasing,
  // the normal is extrapolated and pointed anywhere; this always lies on the pixel's ray
  vec3 d = normalize(vWorld - uCamPos);
  /* At the limb the ground doesn't reach the exact sphere (the mesh is a polyhedron, and relief
     sinks the sea floor) and, with antialiasing, it only covers part of the edge pixels. Cutting
     right at the sphere left those gaps black: a dotted line around the planet. The cut goes a
     bit further in, and there the depth test hides the air behind the ground. */
  float perigeo = length(cross(uCamPos, d));
  if (raySphere(uCamPos, d, 1.0 - uHueco - 1.5 * fwidth(perigeo)).x > 0.0) discard;
  vec2 ta = raySphere(uCamPos, d, ATM_TOP);
  float t0 = max(ta.x, 0.0), t1 = ta.y;
  if (t1 <= t0) discard;
  vec3 tr;
  vec3 col = toneMap(inscatter(uCamPos, d, t0, t1, uLightDir, muestraAire(gl_FragCoord.xy), tr));
  frag = vec4(col, 1.0);
  fragTrans = vec4(tr * clamp(1.0 - 1.6 * dot(col, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0), 1.0);
}";

        /* Clouds seen from outside: the cloud mod's map on a sphere at the layer's height, with
           the same lighting as in the sky and the haze of the air left between the camera and
           the cloud. */
        const string CloudFS = Header + AtmosphereGlsl + NubesGlsl + @"
in vec2 vUv;
in vec3 vDir;
in vec3 vWorld;
uniform sampler2D uCloudTex;
uniform float uCloudOff, uCloudAmt, uCloudR;
uniform vec3 uCamPos, uLightDir;
uniform int uLit;
out vec4 frag;
void main() {
  vec3 nd = normalize(vDir);
  vec2 uvN = nubeUv(nd, vec2(vUv.x + uCloudOff, vUv.y));
  vec4 nube = textureGrad(uCloudTex, vec2(fract(uvN.x), uvN.y), dFdx(vUv), dFdy(vUv));
  float a = clamp(nube.a * uCloudAmt * nubeVida(nd), 0.0, 1.0);
  if (a < 0.002) discard;
  if (uLit == 0) { frag = vec4(nube.rgb, a); return; }
  vec3 nc = normalize(vDir);
  // the light at the layer's real height, even if it's drawn higher with exaggerated relief
  vec3 luz = uSunI * sunTransmittance(nc * uCloudR, uLightDir) * max(dot(nc, uLightDir), 0.0) * 0.55
           + uSunI * vec3(0.05, 0.07, 0.12) * 0.5;
  vec3 col = nube.rgb * luz / PI;
  if (uAtmos != 0) {
    vec3 d = normalize(vWorld - uCamPos);
    vec2 ta = raySphere(uCamPos, d, ATM_TOP);
    float t0 = max(ta.x, 0.0), t1 = min(length(vWorld - uCamPos), ta.y);
    if (t1 > t0) {
      vec3 tr;
      vec3 ins = inscatter(uCamPos, d, t0, t1, uLightDir, muestraAire(gl_FragCoord.xy), tr);
      col = col * tr + ins;
    }
  }
  frag = vec4(toneMap(col), a);
}";

        /* Unit direction + radius kept separate: the shader can lift the line above the relief
           and rotate the rings without renormalizing anything. In the sky view there's no
           usable depth buffer (the ground is meters away and orbits thousands of kilometers),
           so the planet hides the lines with a per-vertex ray cut. */
        const string LineVS = @"#version 330 core
in vec3 aDir;
in float aRad;
in vec2 aUv;
uniform mat4 uProj, uView;
uniform sampler2D uHeight;
uniform float uRelief, uHeightOff, uHMin, uHMax, uRadius, uLift, uUseRelief, uLonShift, uPointSize;
uniform int uOcclude;
uniform vec3 uOccEye;
uniform float uOccC;
out float vOcc;
void main() {
  float r = aRad + uLift;
  if (uUseRelief > 0.5 && uRelief > 0.0) {
    float lum = dot(texture(uHeight, vec2(fract(aUv.x + uHeightOff), aUv.y)).rgb, vec3(0.2126, 0.7152, 0.0722));
    r += ((uHMin + lum * (uHMax - uHMin)) / uRadius) * uRelief;
  }
  /* Subtracts uLonShift from the longitude: how much Kerbin has rotated since the rings were
     built, a rotation around the north axis (Y). */
  float c = cos(uLonShift), s = sin(uLonShift);
  vec3 d = vec3(aDir.x * c - aDir.z * s, aDir.y, aDir.x * s + aDir.z * c);
  vec3 p = d * r;
  vOcc = 0.0;
  if (uOcclude != 0) {
    vec3 v = p - uOccEye;
    float L = length(v);
    vec3 dir = v / L;
    float b = dot(uOccEye, dir);
    float disc = b * b - uOccC;
    if (disc > 0.0) {
      float t = -b - sqrt(disc);
      if (t > 0.0 && t < L) vOcc = 1.0;
    }
  }
  gl_Position = uProj * uView * vec4(p, 1.0);
  gl_PointSize = uPointSize;
}";

        const string LineFS = @"#version 330 core
in float vOcc;
uniform vec4 uLineColor;
out vec4 frag;
void main() {
  if (vOcc > 0.5) discard;
  frag = uLineColor;
}";

        /* Viewer convention: u = (lon+180)/360, v = (90-lat)/180. */
        public static double[] Sph(double lat, double lon, double r)
        {
            double a = lat * D2R, b = lon * D2R, ca = Math.Cos(a);
            return new[] { r * ca * Math.Sin(b), r * Math.Sin(a), r * ca * Math.Cos(b) };
        }

        static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        static double Len(double[] a) => Math.Sqrt(Dot(a, a));
        static double[] Add(double[] a, double[] b, double k = 1) => new[] { a[0] + b[0] * k, a[1] + b[1] * k, a[2] + b[2] * k };
        static double[] Scale(double[] a, double k) => new[] { a[0] * k, a[1] * k, a[2] * k };
        static double[] Cross(double[] a, double[] b) =>
            new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        static double[] Norm(double[] a) { double l = Len(a); return l > 0 ? Scale(a, 1 / l) : new double[] { 0, 1, 0 }; }

        /* Local axes at a point: up (radial), east and north. */
        static void LocalBasis(double[] p, out double[] up, out double[] east, out double[] north)
        {
            up = Norm(p);
            east = Cross(new double[] { 0, 1, 0 }, up);
            east = Len(east) < 1e-9 ? new double[] { 1, 0, 0 } : Norm(east);
            north = Cross(up, east);
        }

        public void Init()
        {
            if (prog != null) return;
            prog = new ShaderProgram(VS, FS, ("aPos", 0), ("aUv", 1));
            atmProg = new ShaderProgram(VS, AtmFS, ("aPos", 0), ("aUv", 1));
            cloudProg = new ShaderProgram(VS, CloudFS, ("aPos", 0), ("aUv", 1));
            lineProg = new ShaderProgram(LineVS, LineFS, ("aDir", 0), ("aRad", 1), ("aUv", 2));

            const int cols = MallaCols, rows = MallaCols / 2;
            var pos = new float[(cols + 1) * (rows + 1) * 3];
            var uv = new float[(cols + 1) * (rows + 1) * 2];
            var idx = new uint[cols * rows * 6];
            int pi = 0, ui = 0, ii = 0;
            /* The seam column is duplicated (u=0 and u=1): if the vertices were stitched, u
               would go from 1 to 0 inside a triangle and a strip with the whole texture
               squeezed in would appear. */
            for (int y = 0; y <= rows; y++)
            {
                double v = (double)y / rows, lat = 90 - v * 180;
                for (int x = 0; x <= cols; x++)
                {
                    double u = (double)x / cols, lon = -180 + u * 360;
                    var p = Sph(lat, lon, 1);
                    pos[pi++] = (float)p[0]; pos[pi++] = (float)p[1]; pos[pi++] = (float)p[2];
                    uv[ui++] = (float)u; uv[ui++] = (float)v;
                }
            }
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < cols; x++)
                {
                    uint a = (uint)(y * (cols + 1) + x), b = a + cols + 1;
                    idx[ii++] = a; idx[ii++] = b; idx[ii++] = a + 1;
                    idx[ii++] = a + 1; idx[ii++] = b; idx[ii++] = b + 1;
                }
            count = idx.Length;

            vao = GL.GenVertexArray();
            GL.BindVertexArray(vao);
            posBuf = GL.GenBuffer();
            GL.BindBuffer(GL.ARRAY_BUFFER, posBuf);
            GL.BufferData(GL.ARRAY_BUFFER, pos, pos.Length, GL.STATIC_DRAW);
            GL.EnableVertexAttribArray(0); GL.VertexAttribPointer(0, 3, GL.FLOAT, false, 0, 0);
            uvBuf = GL.GenBuffer();
            GL.BindBuffer(GL.ARRAY_BUFFER, uvBuf);
            GL.BufferData(GL.ARRAY_BUFFER, uv, uv.Length, GL.STATIC_DRAW);
            GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 2, GL.FLOAT, false, 0, 0);
            idxBuf = GL.GenBuffer();
            GL.BindBuffer(GL.ELEMENT_ARRAY_BUFFER, idxBuf);
            GL.BufferData(GL.ELEMENT_ARRAY_BUFFER, idx, idx.Length, GL.STATIC_DRAW);
            GL.BindVertexArray(0);

            trackG = NewLineBuf();
            trackS = NewLineBuf();
            orbits = NewLineBuf();
            rutas = NewLineBuf();
            InitSky();
        }

        static LineBuf NewLineBuf()
        {
            var lb = new LineBuf { Vao = GL.GenVertexArray(), Buf = GL.GenBuffer() };
            GL.BindVertexArray(lb.Vao);
            GL.BindBuffer(GL.ARRAY_BUFFER, lb.Buf);
            GL.EnableVertexAttribArray(0); GL.VertexAttribPointer(0, 3, GL.FLOAT, false, 24, 0);
            GL.EnableVertexAttribArray(1); GL.VertexAttribPointer(1, 1, GL.FLOAT, false, 24, 12);
            GL.EnableVertexAttribArray(2); GL.VertexAttribPointer(2, 2, GL.FLOAT, false, 24, 16);
            GL.BindVertexArray(0);
            return lb;
        }

        static void Fill(LineBuf lb, float[] data, int n)
        {
            GL.BindBuffer(GL.ARRAY_BUFFER, lb.Buf);
            GL.BufferData(GL.ARRAY_BUFFER, data, n * 6, GL.DYNAMIC_DRAW);
            lb.N = n;
        }

        /* Orbital track: the ground footprint and the path at its real altitude, both in the
           body-fixed frame. */
        public void SetTrack(IReadOnlyList<TrackPoint> points, bool space = true)
        {
            if (points == null || points.Count < 2) { trackG.N = 0; trackS.N = 0; return; }
            int n = points.Count;
            var ground = new float[n * 6];
            var sp = new float[n * 6];
            for (int i = 0; i < n; i++)
            {
                var p = points[i];
                var d = Sph(p.Lat, p.Lon, 1);
                float u = (float)((Geo.WrapLon(p.Lon) + 180) / 360), v = (float)((90 - p.Lat) / 180);
                float rs = (float)((Body.Radius + p.Alt) / Body.Radius);
                int o = i * 6;
                ground[o] = (float)d[0]; ground[o + 1] = (float)d[1]; ground[o + 2] = (float)d[2];
                ground[o + 3] = 1; ground[o + 4] = u; ground[o + 5] = v;
                sp[o] = (float)d[0]; sp[o + 1] = (float)d[1]; sp[o + 2] = (float)d[2];
                sp[o + 3] = rs; sp[o + 4] = u; sp[o + 5] = v;
            }
            Fill(trackG, ground, n);
            Fill(trackS, sp, n);
            trackSpace = space;
        }

        /* Rings for several vessels. A Keplerian orbit is an ellipse fixed in space and what
           rotates is Kerbin underneath: they're built once and each frame they're only rotated
           in the shader. */
        public void SetOrbits(List<OrbitRing> list)
        {
            orbitSegs.Clear();
            if (list == null || list.Count == 0) { orbits.N = 0; return; }
            int total = 0;
            foreach (var o in list) total += o.Points.Count;
            var data = new float[total * 6];
            int k = 0;
            foreach (var o in list)
            {
                int off = k;
                foreach (var p in o.Points)
                {
                    var d = Sph(p.Lat, p.Lon, 1);
                    int i = k * 6;
                    data[i] = (float)d[0]; data[i + 1] = (float)d[1]; data[i + 2] = (float)d[2];
                    data[i + 3] = (float)((Body.Radius + p.Alt) / Body.Radius);
                    k++;
                }
                orbitSegs.Add((off, o.Points.Count, o.Color.WithAlpha(o.Alpha)));
            }
            Fill(orbits, data, total);
        }

        /* The planner's routes (air, sea and land), stuck to the ground with its relief. */
        public void SetRutas(List<(IReadOnlyList<LatLon> Pts, ColorF Color)> list)
        {
            rutaSegs.Clear();
            if (rutas == null) return;
            if (list == null || list.Count == 0) { rutas.N = 0; return; }
            int total = 0;
            foreach (var r in list) total += r.Pts.Count;
            var data = new float[total * 6];
            int k = 0;
            foreach (var r in list)
            {
                int off = k;
                foreach (var p in r.Pts)
                {
                    var d = Sph(p.Lat, p.Lon, 1);
                    int i = k * 6;
                    data[i] = (float)d[0]; data[i + 1] = (float)d[1]; data[i + 2] = (float)d[2];
                    data[i + 3] = 1;
                    data[i + 4] = (float)((Geo.WrapLon(p.Lon) + 180) / 360); data[i + 5] = (float)((90 - p.Lat) / 180);
                    k++;
                }
                rutaSegs.Add((off, r.Pts.Count, r.Color));
            }
            Fill(rutas, data, total);
        }

        public void SetOrbitShift(double deg) => orbitShift = (((deg % 360) + 360) % 360) * D2R;
        public double OrbitShiftRad => orbitShift;

        /* Scene size: the farthest orbit. It sets how far the wheel lets you pull back and the
           clipping planes. */
        public void SetScene(double maxRadius)
        {
            SceneR = Math.Max(1.2, maxRadius);
            MaxDist = Math.Max(12, SceneR * 3);
            if (CamDist > MaxDist) CamDist = MaxDist;
        }

        public void SetMinDist(double d)
        {
            MinDist = Math.Max(1.02, d);
            if (CamDist < MinDist) CamDist = Math.Min(MinDist, MaxDist);
        }

        /* Latitude and longitude under the camera, whatever the mode. */
        /* Where the eye is, whatever the mode: latitude, longitude and height above the terrain
           in meters. */
        public (double Lat, double Lon, double Agl) EyeGround()
        {
            var e = CurrentCam().Eye;
            double l = Len(e);
            double lat = Math.Asin(Math.Clamp(e[1] / l, -1, 1)) * R2D, lon = Geo.WrapLon(Math.Atan2(e[0], e[2]) * R2D);
            double suelo = GroundAt?.Invoke(lat, lon) ?? 0;
            return (lat, lon, (l - 1) * Body.Radius - Math.Max(0, suelo));
        }

        public LatLon Center()
        {
            // the planet view looks at (CamLat, CamLon); tilted, the eye isn't directly above
            if (Mode == CamMode.Planet && !transActive) return new LatLon(CamLat, Geo.WrapLon(CamLon));
            var e = CurrentCam().Eye;
            double l = Len(e);
            return new LatLon(Math.Asin(Math.Clamp(e[1] / l, -1, 1)) * R2D, Geo.WrapLon(Math.Atan2(e[0], e[2]) * R2D));
        }

        public double EyeDistance => Len(CurrentCam().Eye);

        public void SetCenter(double lat, double lon, double dist = 0)
        {
            CamLat = Math.Clamp(lat, -89.9, 89.9);
            CamLon = lon;
            if (dist > 0) CamDist = Math.Clamp(dist, MinDist, MaxDist);
        }

        /* ------------------------------------------------------------ camera */

        Cam TargetCam()
        {
            switch (Mode)
            {
                case CamMode.Focus:
                {
                    LocalBasis(FocusTarget, out var up, out var east, out var north);
                    double az = FocusAz * D2R, el = FocusEl * D2R;
                    var heading = Add(Scale(north, Math.Cos(az)), east, Math.Sin(az));
                    var o = Add(Scale(heading, -Math.Cos(el)), up, Math.Sin(el));
                    return new Cam { Eye = Add(FocusTarget, o, FocusDist), Target = FocusTarget, Up = up, Fov = 45 };
                }
                case CamMode.Free:
                {
                    var eye = FreePos();
                    LocalBasis(eye, out var up, out var east, out var north);
                    double az = FreeAz * D2R, el = FreeEl * D2R;
                    var f = Add(Scale(Add(Scale(north, Math.Cos(az)), east, Math.Sin(az)), Math.Cos(el)), up, Math.Sin(el));
                    return new Cam { Eye = eye, Target = Add(eye, f), Up = up, Fov = SkyFov };
                }
                case CamMode.Sky:
                {
                    var eye = ObserverPos();
                    LocalBasis(eye, out var up, out var east, out var north);
                    double az = SkyAz * D2R, el = SkyEl * D2R;
                    var f = Add(Scale(Add(Scale(north, Math.Cos(az)), east, Math.Sin(az)), Math.Cos(el)), up, Math.Sin(el));
                    return new Cam { Eye = eye, Target = Add(eye, f), Up = up, Fov = SkyFov };
                }
                default:
                {
                    /* It looks at the terrain point (CamLat, CamLon) from CamDist. From afar,
                       straight down, as always; as the camera goes down it tilts toward the
                       horizon, in the chosen heading, like a digital globe. */
                    double suelo = SueloR(CamLat, CamLon);
                    var up = Sph(CamLat, CamLon, 1);
                    double rango = Math.Max(CamDist - 1 - suelo, 1e-7);
                    double tau = Inclinacion(rango * Body.Radius) * D2R;
                    LocalBasis(up, out var u, out var east, out var north);
                    double hd = CamHeading * D2R;
                    var hdir = Add(Scale(north, Math.Cos(hd)), east, Math.Sin(hd));
                    var p = Scale(up, 1 + suelo);
                    var eye = Add(p, Add(Scale(u, Math.Cos(tau)), hdir, -Math.Sin(tau)), rango);
                    return new Cam { Eye = eye, Target = p, Up = hdir, Fov = 45 };
                }
            }
        }

        static double SuaveEntre(double x, double a, double b)
        {
            double t = Math.Clamp((x - a) / (b - a), 0, 1);
            return t * t * (3 - 2 * t);
        }

        /* Terrain height in radii (0 at sea). */
        double SueloR(double lat, double lon) => Math.Max(0, GroundAt?.Invoke(lat, lon) ?? 0) / Body.Radius;

        /* Tilt of the planet camera according to the distance to the ground: vertical above 120
           km, 70° below 1.5 km, and smooth in between, on a logarithmic scale. */
        static double Inclinacion(double rangoM)
        {
            double k = Math.Clamp((Math.Log(Math.Max(rangoM, 1)) - Math.Log(1500)) / (Math.Log(120000) - Math.Log(1500)), 0, 1);
            k = k * k * (3 - 2 * k);
            return 70 * (1 - k);
        }

        /* The planet view is so close that it's painted with the flight ground. */
        public bool PlanetaCerca => Mode == CamMode.Planet && Len(CurrentCam().Eye) < RadioCerca;

        /* Rotate the planet view's heading (only noticeable with the camera tilted). */
        public void GirarRumbo(double grados) => CamHeading = ((CamHeading + grados) % 360 + 360) % 360;

        /* The camera at this moment: the mode's, or a blend if there's a transition. The eye is
           interpolated over the sphere (direction and radius separately) so it doesn't go
           through the planet when moving from one side to the other. */
        Cam CurrentCam()
        {
            var c = TargetCam();
            if (!transActive) return c;
            double t = (Stopwatch.GetTimestamp() - transStart) / (double)Stopwatch.Frequency / TransDur;
            if (t >= 1) { transActive = false; return c; }
            double k = t * t * (3 - 2 * t);

            double r0 = Len(trans0.Eye), r1 = Len(c.Eye);
            var d0 = Scale(trans0.Eye, 1 / r0);
            var d1 = Scale(c.Eye, 1 / r1);
            double ang = Math.Acos(Math.Clamp(Dot(d0, d1), -1, 1));
            double[] dir;
            if (ang < 1e-6) dir = d1;
            else
            {
                double s = Math.Sin(ang);
                dir = Add(Scale(d0, Math.Sin((1 - k) * ang) / s), d1, Math.Sin(k * ang) / s);
            }
            var up = Add(Scale(trans0.Up, 1 - k), c.Up, k);
            return new Cam
            {
                Eye = Scale(dir, r0 + (r1 - r0) * k),
                Target = Add(Scale(trans0.Target, 1 - k), c.Target, k),
                Up = Len(up) < 1e-6 ? c.Up : Norm(up),
                Fov = trans0.Fov + (c.Fov - trans0.Fov) * k
            };
        }

        void BeginTransition()
        {
            trans0 = CurrentCam();
            transStart = Stopwatch.GetTimestamp();
            transActive = true;
        }

        void SetMode(CamMode m)
        {
            if (m == Mode) return;
            BeginTransition();
            Mode = m;
        }

        /* Moves the focus to a point (a vessel): the camera keeps the side it was looking from
           and closes in rotating around it. */
        public void EnterFocus(double[] target)
        {
            FocusTarget = target;
            if (Mode == CamMode.Focus) return;
            var eye = CurrentCam().Eye;
            var o = Add(eye, target, -1);
            double len = Len(o);
            if (len > 1e-9)
            {
                LocalBasis(target, out var up, out var east, out var north);
                o = Scale(o, 1 / len);
                double el = Math.Asin(Math.Clamp(Dot(o, up), -1, 1));
                var h = Add(Scale(up, Math.Sin(el)), o, -1);          // -cos(el)·rumbo
                FocusAz = Math.Atan2(Dot(h, east), Dot(h, north)) * R2D;
                // well off to the side and at a good distance: so the vessel shows against the horizon
                FocusEl = Math.Clamp(el * R2D, 10, 40);
                FocusDist = Math.Clamp(len * 0.3, 0.04, 1.0);
            }
            SetMode(CamMode.Focus);
        }

        /* Zooms in at once (with a transition) to a distance at which the focused vessel fills
           a good part of the screen. */
        public bool ZoomToFocusModel()
        {
            if (Mode != CamMode.Focus || FocusModel == null) return false;
            BeginTransition();
            FocusDist = Math.Max(FocusMinDist, FocusModel.Radius * 3.5 / Body.Radius);
            return true;
        }

        /* Returns the focus to the planet's center, from wherever the camera was. */
        public void ExitFocus()
        {
            if (Mode != CamMode.Focus) return;
            var eye = CurrentCam().Eye;
            double l = Len(eye);
            CamLat = Math.Clamp(Math.Asin(Math.Clamp(eye[1] / l, -1, 1)) * R2D, -89.9, 89.9);
            CamLon = Math.Atan2(eye[0], eye[2]) * R2D;
            CamDist = Math.Clamp(Math.Max(l, 1.3), MinDist, MaxDist);
            SetMode(CamMode.Planet);
        }

        public void EnterSky() => SetMode(CamMode.Sky);

        public void ExitSky(double dist)
        {
            if (Mode != CamMode.Sky) return;
            CamLat = Math.Clamp(ObsLat, -89.9, 89.9);
            CamLon = ObsLon;
            CamDist = Math.Clamp(dist, MinDist, MaxDist);
            SetMode(CamMode.Planet);
        }

        /* ------------------------------------------------------------ interaction */

        double dragX, dragY, dragA, dragB;
        bool dragMoved;
        public bool Dragging { get; private set; }

        public void BeginDrag(double x, double y)
        {
            Dragging = true; dragMoved = false;
            dragX = x; dragY = y;
            switch (Mode)
            {
                case CamMode.Focus: dragA = FocusAz; dragB = FocusEl; break;
                case CamMode.Sky: dragA = SkyAz; dragB = SkyEl; break;
                case CamMode.Free: dragA = FreeAz; dragB = FreeEl; break;
                default: dragA = CamLat; dragB = CamLon; break;
            }
        }

        /* Returns true the first time the drag goes past 3 px. */
        public bool Drag(double x, double y)
        {
            if (!Dragging) return false;
            bool first = false;
            double dx = x - dragX, dy = y - dragY;
            if (!dragMoved && Math.Sqrt(dx * dx + dy * dy) > 3 * S) { dragMoved = true; first = true; }
            if (!dragMoved) return false;
            transActive = false;
            switch (Mode)
            {
                case CamMode.Focus:
                    // as in the planet view, what's grabbed follows the cursor
                    FocusAz = dragA + dx / S * 0.35;
                    FocusEl = Math.Clamp(dragB + dy / S * 0.35, -80, 85);
                    break;
                case CamMode.Sky:
                {
                    // the grabbed sky follows the cursor
                    double degPerPx = SkyFov / Math.Max(1, H);
                    SkyAz = ((dragA - dx * degPerPx) % 360 + 360) % 360;
                    SkyEl = Math.Clamp(dragB + dy * degPerPx, -89, 89);
                    break;
                }
                case CamMode.Free:
                {
                    // looking around while flying: same as in the sky
                    double degPerPx = SkyFov / Math.Max(1, H);
                    FreeAz = ((dragA - dx * degPerPx) % 360 + 360) % 360;
                    FreeEl = Math.Clamp(dragB + dy * degPerPx, -89, 89);
                    break;
                }
                default:
                {
                    /* The grabbed terrain follows the cursor. With heading 0 east is to the
                       right, so dragging right lowers the longitude; with another heading, the
                       same thing rotated. */
                    double ax = Arc(dx), ay = Arc(dy), h = CamHeading * D2R;
                    CamLat = Math.Clamp(dragA + ay * Math.Cos(h) + ax * Math.Sin(h), -89.9, 89.9);
                    CamLon = dragB + ay * Math.Sin(h) - ax * Math.Cos(h);
                    break;
                }
            }
            return first;
        }

        public bool EndDrag()
        {
            bool moved = dragMoved;
            Dragging = false; dragMoved = false;
            return moved;
        }

        /* positive `notches` zooms in, like the Windows wheel. */
        public void Wheel(double notches)
        {
            switch (Mode)
            {
                case CamMode.Focus:
                    // from hundreds of kilometers to a few meters: each notch has to cover a lot
                    FocusDist = Math.Clamp(FocusDist * Math.Exp(-notches * 0.25), FocusMinDist, MaxDist);
                    break;
                case CamMode.Sky:
                    SkyFov = Math.Clamp(SkyFov * Math.Exp(-notches * 0.1), 3, 110);
                    break;
                case CamMode.Free:
                    // when flying, the wheel is the throttle
                    FreeSpeedStep((int)Math.Round(notches));
                    break;
                default:
                {
                    /* What gets closer is the distance to the ground, not to the center: that
                       way you go from orbit down to the terrain with the same gesture, each
                       notch 22%. */
                    double suelo = SueloR(CamLat, CamLon);
                    double rango = Math.Max(CamDist - 1 - suelo, RangoMinimoM / Body.Radius);
                    rango = Math.Max(rango * Math.Exp(-notches * 0.25), RangoMinimoM / Body.Radius);
                    CamDist = Math.Clamp(1 + suelo + rango, MinDist, MaxDist);
                    break;
                }
            }
        }

        /* Surface arc, in degrees, corresponding to dragging `px` pixels from the center. With
           the camera at distance d and the point at an angle α from the view axis, θ = asin(d ·
           sin α) − α: the grabbed point follows the cursor. */
        double Arc(double px)
        {
            double h = Math.Max(1, H);
            double d = CamDist;
            int sgn = px < 0 ? -1 : 1;
            double Conv(double a)
            {
                double s = Math.Min(0.95, d * Math.Sin(a));
                return Math.Asin(s) - Math.Asin(s / d);
            }
            double ang = Math.Atan((Math.Abs(px) / (h / 2)) * Math.Tan(22.5 * D2R));
            double aMax = Math.Asin(Math.Min(1, 0.95 / d));
            if (ang <= aMax) return sgn * Conv(ang) * R2D;
            double eps = Math.Max(1e-4, aMax * 0.02);
            double slope = (Conv(aMax) - Conv(aMax - eps)) / eps;
            return sgn * (Conv(aMax) + (ang - aMax) * slope) * R2D;
        }

        /* Direction of the ray leaving the camera through a pixel. */
        double[] RayDir(double px, double py)
        {
            double x = (px / W) * 2 - 1;
            double y = 1 - (py / H) * 2;
            double t = Math.Tan(fovL * D2R / 2), aspect = (double)W / H;
            /* Screen right = forward × up. With (up × forward) the vector comes out with the
               opposite sign and picking ends up mirrored relative to the drawing. */
            var fx = Cross(fwdL, upL);
            fx = Len(fx) < 1e-9 ? new double[] { 1, 0, 0 } : Norm(fx);
            var fy = Cross(fx, fwdL);
            return Norm(new[]
            {
                fwdL[0] + fx[0] * x * t * aspect + fy[0] * y * t,
                fwdL[1] + fx[1] * x * t * aspect + fy[1] * y * t,
                fwdL[2] + fx[2] * x * t * aspect + fy[2] * y * t
            });
        }

        /* Ray from the camera through the pixel -> first hit with the sphere. */
        public LatLon? Pick(double px, double py)
        {
            var d = RayDir(px, py);
            var eye = eyeL;
            double b = 2 * Dot(eye, d);
            double c = Dot(eye, eye) - 1;
            double disc = b * b - 4 * c;
            if (disc < 0) return null;
            double s = (-b - Math.Sqrt(disc)) / 2;
            if (s < 0) return null;
            var q = Add(eye, d, s);
            return new LatLon(Math.Asin(Math.Clamp(q[1], -1, 1)) * R2D, Geo.WrapLon(Math.Atan2(q[0], q[2]) * R2D));
        }

        /* The pin closest to the cursor, with preference for vessels. */
        public GlobePin HitPin(double x, double y)
        {
            GlobePin best = null;
            double bestD = double.MaxValue, r = 10 * S;
            foreach (var p in Pins)
            {
                if (!p.OnScreen || p.Hidden) continue;
                double d = Math.Sqrt((p.Sx - x) * (p.Sx - x) + (p.Sy - y) * (p.Sy - y));
                if (d > r) continue;
                if (p.Vessel) d -= r;                 // at equal distance, the vessel wins
                if (d < bestD) { bestD = d; best = p; }
            }
            return best;
        }

        /* Projects a point in space to the screen; false if it's behind the camera. */
        public bool ToScreen(double[] p, out double sx, out double sy)
        {
            double ex = view[0] * p[0] + view[4] * p[1] + view[8] * p[2] + view[12];
            double ey = view[1] * p[0] + view[5] * p[1] + view[9] * p[2] + view[13];
            double ez = view[2] * p[0] + view[6] * p[1] + view[10] * p[2] + view[14];
            double cw = -ez;
            sx = sy = 0;
            if (cw <= 0) return false;
            sx = (proj[0] * ex / cw * 0.5 + 0.5) * W;
            sy = (-proj[5] * ey / cw * 0.5 + 0.5) * H;
            return true;
        }

        /* ------------------------------------------------------------------ render */

        void SetupCamera(Cam cam, double near, double far)
        {
            Mat4.Perspective(proj, cam.Fov * D2R, (double)W / H, near, far);
            Mat4.LookAt(view, cam.Eye, cam.Target, cam.Up);
            eyeL = cam.Eye;
            fwdL = Norm(Add(cam.Target, cam.Eye, -1));
            upL = cam.Up;
            fovL = cam.Fov;
        }

        /* The globe's cloud layer: over the ground and the lines below it, without writing
           depth so the atmosphere and the orbits stay visible. */
        void DrawGlobeClouds(double[] eye, double[] lightDir)
        {
            if (!GlobeClouds || CloudTex == null || CloudAmount <= 0) return;
            double alt = CloudAlt / Body.Radius;
            double scale = 1 + alt * Math.Max(HeightTex != null ? Relief : 0, 1);
            cloudProg.Use();
            cloudProg.Mat("uProj", proj);
            cloudProg.Mat("uView", view);
            cloudProg.Float("uScale", scale);
            cloudProg.Float("uRelief", 0);
            cloudProg.Float("uCloudR", 1 + alt);
            cloudProg.Float("uCloudOff", NubeGiro());
            NubeUniforms(cloudProg, -1);
            cloudProg.Float("uCloudAmt", CloudAmount);
            cloudProg.Vec3("uCamPos", eye[0], eye[1], eye[2]);
            cloudProg.Vec3("uLightDir", lightDir[0], lightDir[1], lightDir[2]);
            cloudProg.Int("uLit", Light ? 1 : 0);
            AtmosUniforms(cloudProg, 8);
            BindTex(0, CloudTex); cloudProg.Int("uCloudTex", 0);
            GL.BindVertexArray(vao);
            GL.Enable(GL.BLEND);
            GL.BlendFunc(GL.SRC_ALPHA, GL.ONE_MINUS_SRC_ALPHA);
            GL.CullFace(Len(eye) > scale ? GL.BACK : GL.FRONT);  // below the layer you see its inner face
            GL.DepthMask(false);
            GL.DrawElements(GL.TRIANGLES, count, GL.UNSIGNED_INT, 0);
            GL.DepthMask(true);
            GL.CullFace(GL.BACK);
            GL.Disable(GL.BLEND);
        }

        public void Render(Batch2D batch, TextCache tc)
        {
            Init();
            var cam = CurrentCam();
            /* Near the surface the depth buffer isn't enough to tell ground meters away from an
               orbit hundreds of kilometers away: there the sky view's ray tracing is used, also
               midway through a transition. */
            if (Mode == CamMode.Sky || Mode == CamMode.Free || ((Mode == CamMode.Planet || transActive) && Len(cam.Eye) < RadioCerca))
            {
                RenderSky(batch, tc, cam);
                return;
            }

            GL.Viewport(0, 0, W, H);
            GL.ClearColor(0.004f, 0.006f, 0.010f, 1);
            GL.Clear(GL.COLOR_BUFFER_BIT | GL.DEPTH_BUFFER_BIT);

            /* Clipping planes according to distance: with a fixed near plane and the camera
               hundreds of radii away, depth runs out of precision; and next to a vessel a near
               plane of a few meters is needed. */
            double h = Math.Max(1e-5, Len(cam.Eye) - 1);
            double toTarget = Len(Add(cam.Target, cam.Eye, -1));
            double near = Math.Max(2e-5, Math.Min(h * 0.5, toTarget * 0.004));
            double far = Len(cam.Eye) + SceneR + 1;
            SetupCamera(cam, near, far);
            var eye = cam.Eye;
            DrawStars();

            var lightDir = SunDir;
            GL.Enable(GL.DEPTH_TEST);
            GL.Disable(GL.BLEND);
            GL.Enable(GL.CULL_FACE);
            GL.CullFace(GL.BACK);
            GL.DepthMask(true);

            GL.BindVertexArray(vao);
            prog.Use();
            prog.Mat("uProj", proj);
            prog.Mat("uView", view);
            prog.Float("uScale", 1);
            prog.Float("uRadius", Body.Radius);
            prog.Float("uRelief", HeightTex != null ? Relief : 0);
            prog.Float("uHeightOff", HeightOff / 360);
            prog.Float("uHMin", HMin);
            prog.Float("uHMax", HMax);
            prog.Vec2("uHeightSize", HeightTex?.Width ?? 1, HeightTex?.Height ?? 1);
            prog.Float("uColorOff", ColorOff / 360);
            prog.Float("uBiomeOff", BiomeOff / 360);
            prog.Float("uBiomeAmt", BiomeTex != null ? BiomeAmt : 0);
            prog.Int("uHasColor", ColorTex != null ? 1 : 0);
            prog.Int("uHasBiome", BiomeTex != null ? 1 : 0);
            prog.Int("uHasScan", ScanTex != null ? 1 : 0);
            prog.Float("uAltMin", AltMin);
            prog.Float("uAltMax", AltMax);
            prog.Float("uAltAmt", HeightTex != null ? AltAmt : 0);
            prog.Float("uScanAmt", ScanTex != null ? ScanAmt : 0);
            prog.Vec3("uLightDir", lightDir[0], lightDir[1], lightDir[2]);
            prog.Int("uLit", Light ? 1 : 0);
            prog.Int("uHasHeight", HeightTex != null ? 1 : 0);
            // per-pixel relief is exaggerated like the mesh, with a minimum so it shows without it
            prog.Float("uBump", Math.Max(Relief, 4));
            prog.Vec3("uCamPos", eye[0], eye[1], eye[2]);
            AtmosUniforms(prog, 16);
            AguaUniforms(prog, DetailTile * 4096);
            FacUniforms(prog, 4, true);
            BindTex(0, ColorTex); prog.Int("uColor", 0);
            BindTex(1, BiomeTex); prog.Int("uBiome", 1);
            BindTex(2, HeightTex); prog.Int("uHeight", 2);
            BindTex(3, ScanTex); prog.Int("uScan", 3);
            GL.DrawElements(GL.TRIANGLES, count, GL.UNSIGNED_INT, 0);

            DrawTrack(eye, false);
            DrawRutas(eye);
            DrawOrbits(eye, false);
            DrawGlobeClouds(eye, lightDir);

            if (Atmosphere && Body.Current.HasAir)
            {
                double scale = (Body.Radius + Body.Atmosphere) / Body.Radius;
                atmProg.Use();
                atmProg.Mat("uProj", proj);
                atmProg.Mat("uView", view);
                atmProg.Float("uScale", scale);
                atmProg.Float("uRelief", 0);
                atmProg.Float("uAtmScale", scale);
                // the sagitta of a cell's diagonal, plus what the relief sinks the lowest point
                atmProg.Float("uHueco", 1 - Math.Cos(Math.Sqrt(2) * Math.PI / MallaCols)
                                        + (HeightTex != null ? Math.Clamp(-HMin * Relief / Body.Radius, 0, 0.5) : 0));
                atmProg.Vec3("uCamPos", eye[0], eye[1], eye[2]);
                atmProg.Vec3("uLightDir", lightDir[0], lightDir[1], lightDir[2]);
                atmProg.Int("uLit", Light ? 1 : 0);
                AtmosUniforms(atmProg, 16);
                GL.BindVertexArray(vao);
                GL.Enable(GL.BLEND);
                GL.BlendFunc(GL.ONE, GL.SRC1_COLOR);     // scattered light added, background attenuated
                // always the shell's inner face: from outside it's the far side, behind the planet, and from
                // inside the atmosphere it's the only one there is
                GL.CullFace(GL.FRONT);
                GL.DepthMask(false);
                GL.DrawElements(GL.TRIANGLES, count, GL.UNSIGNED_INT, 0);
                GL.DepthMask(true);
                GL.CullFace(GL.BACK);
                GL.Disable(GL.BLEND);
            }

            GL.BindVertexArray(0);
            GL.Disable(GL.CULL_FACE);
            GL.Disable(GL.DEPTH_TEST);

            // the moons, the planets and the Sun, in their place (see GlobeView.Cuerpos.cs)
            DrawCuerpos(eye);

            /* The focused vessel with its model, when the camera is close enough for it to be
               more than a dot. */
            modelPixels = 0;
            if (Mode == CamMode.Focus && FocusModel != null && FocusModel.Items.Count > 0)
            {
                var offset = Scale(Add(FocusTarget, eye, -1), Body.Radius);
                double distM = Len(offset);
                double px = FocusModel.Radius / Math.Max(1e-6, distM) * (H / 2.0) / Math.Tan(cam.Fov * D2R / 2);
                if (px > 1.5)
                {
                    modelRenderer ??= new VesselModelRenderer();
                    modelRenderer.Draw(FocusModel, offset, fwdL, upL, cam.Fov, W, H, lightDir, Light, SunlightAt(FocusTarget));
                    modelPixels = px;
                }
            }

            batch.Begin(W, H);
            EtiquetasCuerpos(batch, tc, eye);
            DrawFacEtiquetas(batch, tc, eye, cam.Fov);
            PlacePins(batch, tc, eye, vesselsOnly: false);
            DrawTrazos(batch, eye);
            batch.End();
        }

        double modelPixels;

        static void BindTex(int unit, Texture t)
        {
            GL.ActiveTexture(GL.TEXTURE0 + (uint)unit);
            GL.BindTexture(GL.TEXTURE_2D, t?.Id ?? 0);
        }

        void LineUniforms(double relief, double[] eye, bool occlude)
        {
            lineProg.Use();
            lineProg.Mat("uProj", proj);
            lineProg.Mat("uView", view);
            lineProg.Float("uRadius", Body.Radius);
            lineProg.Float("uRelief", relief);
            lineProg.Float("uHeightOff", HeightOff / 360);
            lineProg.Float("uHMin", HMin);
            lineProg.Float("uHMax", HMax);
            lineProg.Float("uPointSize", 7 * S);
            lineProg.Int("uOcclude", occlude ? 1 : 0);
            lineProg.Vec3("uOccEye", eye[0], eye[1], eye[2]);
            lineProg.Float("uOccC", Dot(eye, eye) - 1);
            BindTex(2, HeightTex);
            lineProg.Int("uHeight", 2);
        }

        void DrawTrack(double[] eye, bool occlude, bool ground = true)
        {
            if (trackG.N < 2 || (!ground && !trackSpace)) return;
            LineUniforms(HeightTex != null && !occlude ? Relief : 0, eye, occlude);
            GL.Enable(GL.BLEND);
            GL.BlendFunc(GL.SRC_ALPHA, GL.ONE_MINUS_SRC_ALPHA);
            GL.Enable(GL.PROGRAM_POINT_SIZE);
            lineProg.Float("uLonShift", 0);

            // path at its altitude, fainter (vessels don't use it: they have their ring)
            if (trackSpace)
            {
                GL.BindVertexArray(trackS.Vao);
                lineProg.Float("uLift", 0);
                lineProg.Float("uUseRelief", 0);
                lineProg.Vec4("uLineColor", 0.66, 0.42, 0.92, 0.55);
                GL.DrawArrays(GL.LINE_STRIP, 0, trackS.N);
            }

            /* The footprint is lifted a hair: the sphere is an inscribed polyhedron and between
               vertices it's below r=1, so a line lying on it sinks. From the ground it isn't
               painted: that extra kilometer would make it cross the sky right above the
               observer. */
            if (ground)
            {
                GL.BindVertexArray(trackG.Vao);
                lineProg.Float("uLift", 0.0016);
                lineProg.Float("uUseRelief", 1);
                lineProg.Vec4("uLineColor", 0.82, 0.55, 1.0, 0.95);
                GL.DrawArrays(GL.LINE_STRIP, 0, trackG.N);

                // periapsis or starting time: first point of the series
                lineProg.Vec4("uLineColor", 1, 1, 1, 1);
                GL.DrawArrays(GL.POINTS, 0, 1);
            }

            GL.Disable(GL.PROGRAM_POINT_SIZE);
            GL.Disable(GL.BLEND);
            GL.BindVertexArray(0);
        }

        void DrawRutas(double[] eye)
        {
            if (rutas.N < 2 || rutaSegs.Count == 0) return;
            LineUniforms(HeightTex != null ? Relief : 0, eye, false);
            lineProg.Float("uLonShift", 0);
            lineProg.Float("uLift", 0.0016);
            lineProg.Float("uUseRelief", 1);
            GL.Enable(GL.BLEND);
            GL.BlendFunc(GL.SRC_ALPHA, GL.ONE_MINUS_SRC_ALPHA);
            GL.BindVertexArray(rutas.Vao);
            foreach (var g in rutaSegs)
            {
                lineProg.Vec4("uLineColor", g.c.R, g.c.G, g.c.B, g.c.A);
                GL.DrawArrays(GL.LINE_STRIP, g.off, g.n);
            }
            GL.Disable(GL.BLEND);
            GL.BindVertexArray(0);
        }

        void DrawOrbits(double[] eye, bool occlude)
        {
            if (orbits.N == 0 || orbitSegs.Count == 0) return;
            LineUniforms(0, eye, occlude);
            lineProg.Float("uUseRelief", 0);
            lineProg.Float("uLift", 0);
            lineProg.Float("uLonShift", orbitShift);
            GL.BindVertexArray(orbits.Vao);
            GL.Enable(GL.BLEND);
            GL.BlendFunc(GL.SRC_ALPHA, GL.ONE_MINUS_SRC_ALPHA);
            GL.DepthMask(false);        // translucent: so they don't hide each other
            foreach (var g in orbitSegs)
            {
                lineProg.Vec4("uLineColor", g.c.R, g.c.G, g.c.B, g.c.A);
                GL.DrawArrays(GL.LINE_STRIP, g.off, g.n);
            }
            GL.DepthMask(true);
            GL.Disable(GL.BLEND);
            GL.BindVertexArray(0);
        }

        /* Does the planet block the camera -> point segment? For a satellite the horizon test
           isn't enough: it can be visible with its vertical behind the limb. */
        static bool TapadoPorPlaneta(double[] p, double[] eye)
        {
            double dx = p[0] - eye[0], dy = p[1] - eye[1], dz = p[2] - eye[2];
            double L = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (L < 1e-12) return false;
            dx /= L; dy /= L; dz /= L;
            double b = 2 * (eye[0] * dx + eye[1] * dy + eye[2] * dz);
            double c = eye[0] * eye[0] + eye[1] * eye[1] + eye[2] * eye[2] - 1;
            double disc = b * b - 4 * c;
            if (disc < 0) return false;
            double s1 = (-b - Math.Sqrt(disc)) / 2;
            return s1 > 0 && s1 < L;
        }

        void PlacePins(Batch2D b, TextCache tc, double[] eye, bool vesselsOnly)
        {
            double camLen = Len(eye);
            double horizon = 1 / camLen;
            var colocados = new List<(double x, double y)>();
            var labelStyle = new TextStyle("Segoe UI", 11 * S, false, unchecked((int)0xFFEAF2FB), true);

            foreach (var m in Pins)
            {
                m.OnScreen = false;
                if (m.Hidden || (vesselsOnly && !m.Vessel)) continue;
                // with the model already in view, the focused vessel's diamond is redundant
                if (modelPixels > 12 && FocusTag != null && m.Tag == FocusTag) continue;
                double r = m.R > 0 ? m.R : 1;
                var p = Sph(m.Lat, m.Lon, r);
                double visible;
                if (r <= 1.0005)
                {
                    double dot = Dot(p, eye) / (camLen * r);
                    if (dot <= horizon) continue;
                    visible = Math.Min(1, (dot - horizon) / 0.12);   // they fade out near the limb
                }
                else
                {
                    if (TapadoPorPlaneta(p, eye)) continue;
                    visible = 1;
                }
                if (!ToScreen(p, out double sx, out double sy)) continue;
                if (sx < -40 * S || sy < -40 * S || sx > W + 40 * S || sy > H + 40 * S) continue;
                m.Sx = sx; m.Sy = sy; m.OnScreen = true;
                float a = (float)visible;

                if (m.Vessel)
                {
                    b.Diamond(sx, sy, 6.5 * S, ColorF.Rgba(0, 0, 0, 0.45f * a));
                    b.Diamond(sx, sy, 5 * S, new ColorF(1, 1, 1, a));
                    b.Diamond(sx, sy, 3.2 * S, m.Color.WithAlpha(a));
                }
                else
                {
                    b.Circle(sx, sy, 6.5 * S, ColorF.Rgba(0, 0, 0, 0.4f * a));
                    b.Circle(sx, sy, 4.5 * S, new ColorF(1, 1, 1, a));
                    b.Circle(sx, sy, 3 * S, m.Color.WithAlpha(a));
                }

                /* From afar several sites fall within a handful of pixels and the labels
                   overlap. The dot always stays; the name, first come first served. */
                bool choca = false;
                foreach (var c in colocados)
                    if (Math.Abs(c.x - sx) < 110 * S && Math.Abs(c.y - sy) < 15 * S) { choca = true; break; }
                if (choca) continue;
                colocados.Add((sx, sy));
                b.Text(tc.Get(m.Name, labelStyle), sx + 10 * S, sy - 8 * S, a);
            }
        }

        public void Dispose()
        {
            prog?.Dispose(); atmProg?.Dispose(); lineProg?.Dispose(); cloudProg?.Dispose();
            modelRenderer?.Dispose();
            DisposeSky();
            DisposeScatters();
            DisposeCuerpos();
            GL.DeleteBuffer(posBuf); GL.DeleteBuffer(uvBuf); GL.DeleteBuffer(idxBuf); GL.DeleteVertexArray(vao);
            foreach (var lb in new[] { trackG, trackS, orbits, rutas })
                if (lb != null) { GL.DeleteBuffer(lb.Buf); GL.DeleteVertexArray(lb.Vao); }
        }
    }
}
