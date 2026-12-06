Shader "Seb.Vis.Text/TextShader"
{
    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent" "Queue" = "Transparent"
        }
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha
        Cull Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            struct InstanceData
            {
                float2 pos;
                float2 size;
                float4 col;
                float fontSize;
                int dataOffset;
                int groupIndex;
            };

            struct TextGroup
            {
                float2 offset;
                float2 maskMin;
                float2 maskMax;
                int useScreenSpace;
            };

            // Data stored for every instance (each individual glyph that needs to be rendered)
            StructuredBuffer<InstanceData> PerInstanceData;
            // Position data for the bezier curves
            StructuredBuffer<float2> BezierData;
            // Metadata for each glyph: bezier data offset, num contours, contour length/s
            StructuredBuffer<int> GlyphMetaData;
            // Info about each block of text being rendered: masks, position offset, etc
            StructuredBuffer<TextGroup> TextGroups;

            float4x4 WorldToClipSpace;
            float2 ScreenSize;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float2 pos : TEXCOORD0;
                float2 worldPos : TEXCOORD1; //
                int dataOffset : TEXCOORD2;
                float4 mask : TEXCOORD3;
                float4 col : TEXCOORD4;
            };

            float2 CalculateWorldUnitsPerPixel()
            {
                float2 screenSizeWorld = unity_OrthoParams.xy * 2; // world-space width & height of orthographic camera
                float2 screenSizePixels = _ScreenParams.xy; // Pixel size of screen
                float2 worldUnitsPerPixel = screenSizeWorld / screenSizePixels;
                return worldUnitsPerPixel;
            }

            float4 WorldToClipPos(float2 pos, bool useScreenSpace, float2 screenSize)
            {
                if (useScreenSpace)
                {
                    float2 uv = pos.xy / screenSize;
                    return float4(uv * 2 - 1, 0, 1);
                }
                float4 clipPos = mul(WorldToClipSpace, float4(pos, 0, 1.0));
                clipPos.y = clipPos.y * _ProjectionParams.x;
                #if UNITY_UV_STARTS_AT_TOP
                clipPos.y = -clipPos.y;
                #endif
                return clipPos;
            }

            v2f vert(appdata v, uint instanceID : SV_InstanceID)
            {
                InstanceData instance = PerInstanceData[instanceID];
                TextGroup group = TextGroups[instance.groupIndex];

                v2f o;
                float2 aaPad = CalculateWorldUnitsPerPixel() * 2;
                float2 quadSize = instance.size + aaPad;

                float2 offset = instance.pos + group.offset;
                float2 worldVertPos = v.vertex * quadSize * instance.fontSize + offset;

                o.vertex = WorldToClipPos(worldVertPos, group.useScreenSpace, ScreenSize);

                o.pos = -quadSize / 2 + quadSize * v.uv;
                o.worldPos = worldVertPos;
                o.dataOffset = instance.dataOffset;
                o.mask = float4(group.maskMin, group.maskMax);
                o.col = instance.col;

                return o;
            }

            // Calculate roots of quadratic equation(value/s for which: a�t ^ 2 + b�t + c = 0)
            float2 CalculateQuadraticRoots(float a, float b, float c)
            {
                const float epsilon = 1e-5;
                float2 roots = -99999;

                // For a straight line, solve: b�t + c = 0; therefore t = -c/b
                if (abs(a) < epsilon)
                {
                    if (b != 0) roots[0] = -c / b;
                }
                else
                {
                    // Solve using quadratic formula: t = (-b � sqrt(b^2 - 4ac)) / (2a)
                    // If the value under the sqrt is negative, the equation has no real roots
                    float discriminant = b * b - 4 * a * c;

                    // Allow discriminant to be slightly negative to avoid a curve being missed due
                    // to precision limitations. Must be clamped to zero before it's used in sqrt though!
                    if (discriminant > -epsilon)
                    {
                        float s = sqrt(max(0, discriminant));
                        roots[0] = (-b + s) / (2 * a);
                        roots[1] = (-b - s) / (2 * a);
                    }
                }

                return roots;
            }

            // Accumulate 3 vertical sub-pixel horizontal-ray coverage samples in a single pass over BezierData
            // (cuts StructuredBuffer VRAM reads by 3x and skips quadratic solves outside the pixel's x band).
            float EvalRayContribution(float p0y, float p2y, float2 a, float2 b, float c0x, float invPixelSize, bool allRight)
            {
                bool isDownwardCurve = p0y > 0 || p2y < 0;
                if (isDownwardCurve)
                {
                    if (p0y < 0 && p2y <= 0) return 0;
                    if (p0y > 0 && p2y >= 0) return 0;
                }
                else
                {
                    if (p0y <= 0 && p2y < 0) return 0;
                    if (p0y >= 0 && p2y > 0) return 0;
                }

                if (p0y == 0 && p2y == 0) return 0;

                float sgn = isDownwardCurve ? 1.0 : -1.0;

                // Convex hull strictly right of pixel: monotonic crossing contributes full unit coverage
                if (allRight) return sgn;

                const float epsilon = 1e-4;
                float2 roots = CalculateQuadraticRoots(a.y, b.y, p0y);
                float contrib = 0;

                if (roots[0] >= -epsilon && roots[0] <= 1.0 + epsilon)
                {
                    float t0 = saturate(roots[0]);
                    float intersect0 = (a.x * t0 + b.x) * t0 + c0x;
                    contrib += saturate(0.5 + intersect0 * invPixelSize) * sgn;
                }

                if (roots[1] >= -epsilon && roots[1] <= 1.0 + epsilon)
                {
                    float t1 = saturate(roots[1]);
                    float intersect1 = (a.x * t1 + b.x) * t1 + c0x;
                    contrib += saturate(0.5 + intersect1 * invPixelSize) * sgn;
                }

                return contrib;
            }

            float CalculateVerticalAA3Coverage(float2 pixelPos, int dataOffset, float pixelSize)
            {
                float invPixelSize = 1.0 / pixelSize;
                float halfPixel = pixelSize * 0.5;
                float yStep = pixelSize * (1.0 / 3.0);

                float cov0 = 0;
                float cov1 = 0;
                float cov2 = 0;

                int pointOffset = GlyphMetaData[dataOffset];
                int numContours = GlyphMetaData[dataOffset + 1];
                dataOffset += 2;

                for (int contourIndex = 0; contourIndex < numContours; contourIndex++)
                {
                    int numPoints = GlyphMetaData[dataOffset + contourIndex];
                    if (numPoints <= 0)
                    {
                        pointOffset += numPoints + 1;
                        continue;
                    }
                    float2 p0 = BezierData[pointOffset] - pixelPos;

                    for (int i = 0; i < numPoints; i += 2)
                    {
                        float2 p1 = BezierData[i + 1 + pointOffset] - pixelPos;
                        float2 p2 = BezierData[i + 2 + pointOffset] - pixelPos;

                        // Broad-phase vertical & left-side AABB cull across all 3 sub-samples at once
                        float minY = min(min(p0.y, p1.y), p2.y);
                        float maxY = max(max(p0.y, p1.y), p2.y);
                        if (maxY >= -yStep && minY <= yStep && max(max(p0.x, p1.x), p2.x) >= -halfPixel)
                        {
                            bool allRight = min(min(p0.x, p1.x), p2.x) > halfPixel;
                            float2 a = p0 - 2.0 * p1 + p2;
                            float2 b = 2.0 * (p1 - p0);

                            cov0 += EvalRayContribution(p0.y + yStep, p2.y + yStep, a, b, p0.x, invPixelSize, allRight);
                            cov1 += EvalRayContribution(p0.y,         p2.y,         a, b, p0.x, invPixelSize, allRight);
                            cov2 += EvalRayContribution(p0.y - yStep, p2.y - yStep, a, b, p0.x, invPixelSize, allRight);
                        }

                        // Reuse p2 as next segment's p0 (saves 1/3 of BezierData loads!)
                        p0 = p2;
                    }

                    pointOffset += numPoints + 1;
                }

                return (saturate(cov0) + saturate(cov1) + saturate(cov2)) * (1.0 / 3.0);
            }

            // Run for every pixel in the glyph's quad mesh
            float4 frag(v2f input) : SV_Target
            {
                // Mask
                float2 worldPos = input.worldPos;
                float2 maskMin = input.mask.xy;
                float2 maskMax = input.mask.zw;
                if (worldPos.x < maskMin.x || worldPos.x > maskMax.x || worldPos.y < maskMin.y || worldPos.y > maskMax.y)
                {
                    return 0;
                }

                // Size of pixel in glyph space
                float pixelSize = ddx(input.pos.x);
                float alpha = input.col.a * CalculateVerticalAA3Coverage(input.pos, input.dataOffset, pixelSize);
                return float4(input.col.rgb, alpha);
            }
            ENDCG
        }
    }
}