#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace AssetStudio.Tests;

internal static class ShaderTranslationDxbcFixtures
{
    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] srcData, nuint srcDataSize, [MarshalAs(UnmanagedType.LPStr)] string? sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entrypoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint obj);

    internal static byte[] GetDxbc(string hlsl, string entry, string target, uint flags = 0, string? sourceName = null)
    {
        byte[] fixture = LoadFixture(hlsl, entry, target, flags, sourceName);
        ValidateProgram(fixture, target);
        if (!OperatingSystem.IsWindows())
            return fixture;

        byte[] compiled = CompileWindows(hlsl, entry, target, flags, sourceName);
        ValidateProgram(compiled, target);
        return compiled;
    }

    private static void ValidateProgram(byte[] dxbc, string target)
    {
        Assert.True(dxbc.AsSpan().StartsWith("DXBC"u8));
        Assert.Equal((uint)dxbc.Length, BinaryPrimitives.ReadUInt32LittleEndian(dxbc.AsSpan(24)));

        uint version = target switch
        {
            "ps_4_0" => 0x00040u,
            "vs_4_0" => 0x10040u,
            "ps_5_0" => 0x00050u,
            "vs_5_0" => 0x10050u,
            "gs_5_0" => 0x20050u,
            "hs_5_0" => 0x30050u,
            "cs_5_0" => 0x50050u,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        ReadOnlySpan<byte> chunk = target.EndsWith("_4_0", StringComparison.Ordinal) ? "SHDR"u8 : "SHEX"u8;
        Assert.True(TryExtractChunk(dxbc, chunk, out var program));
        Assert.Equal(version, BinaryPrimitives.ReadUInt32LittleEndian(program));
    }

    internal static bool TryExtractChunk(ReadOnlySpan<byte> dxbc, ReadOnlySpan<byte> fourCc, out ReadOnlySpan<byte> payload)
    {
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[28..32]);
        for (int i = 0; i < count; i++)
        {
            int off = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(32 + i * 4)..]);
            if (dxbc.Slice(off, 4).SequenceEqual(fourCc))
            {
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(off + 4)..]);
                payload = dxbc.Slice(off + 8, size);
                return true;
            }
        }
        payload = default;
        return false;
    }

    private static byte[] CompileWindows(string hlsl, string entry, string target, uint flags, string? sourceName)
    {
        Assert.True(OperatingSystem.IsWindows(), "Runtime HLSL compilation via d3dcompiler_47 requires Windows.");
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(src, (nuint)src.Length, sourceName, 0, 0, entry, target, flags, 0, out nint code, out nint err);
        try
        {
            if (hr < 0 || code == 0)
            {
                string msg = err != 0 ? Encoding.UTF8.GetString(ReadComBlob(err)) : $"0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({entry}, {target}) failed: {msg}");
            }
            return ReadComBlob(code);
        }
        finally
        {
            ReleaseCom(err);
            ReleaseCom(code);
        }
    }

    private static byte[] ReadComBlob(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        if (ptr == 0 || len == 0) return [];
        byte[] data = new byte[len];
        Marshal.Copy(ptr, data, 0, len);
        return data;
    }

    private static void ReleaseCom(nint obj)
    {
        if (obj == 0) return;
        nint vtbl = Marshal.ReadIntPtr(obj);
        var release = Marshal.GetDelegateForFunctionPointer<ComReleaseProc>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
        _ = release(obj);
    }

    // D3DCompile (d3dcompiler_47.dll 10.0.26100.10248), no defines or includes, Flags2 = 0.
    // The source comes from each test. Normalize checkout line endings without trimming HLSL.
    private static byte[] LoadFixture(string hlsl, string entry, string target, uint flags, string? sourceName)
    {
        string input = $"{flags:X8}\n{sourceName}\n{target}\n{entry}\n{hlsl.ReplaceLineEndings("\n")}";
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        string gzipBase64 = digest switch
        {
            // Matrix layout (vs_5_0)
            "8A99D1FE557C1687DF1FC117FCFA91F6553B8BC13204BCD014945C9EE2F1EEC6" =>
                """
                H4sIAAAAAAAC/6WWz2sTQRTH3+ymta01TSuVUtSutYeKxSamiAeRtmljA2kTsjVUEErsDxuJ3ZBuqIJCKSKCYBE8ePQkQnrowYMH/wZP
                HkQ8ePDoQXuoN+t7mZlkXHbSihMes/ve57357pudJRNz47HtLfNx96+fp8LDH4rPn35mDABG2gCaaEYrBABeoX1Ee9kKkJmYjIfxmrgV
                4PMVNGj6vU83LQFiIhHy9aBZaINoA2jtwMdN8B9MWDJ33ym7sVtQqVSIRTmwgVY06mxIXI+i0eWAuN/Hoc5TBmckl9ZwrsHXCAvuiYbb
                Rv+OeGZC3mq4T+j/gfOQ4L5ruJAJcBIfOiA4y/TnJtBvKVxaw7noH1C4RxruDfrDrN6XdxruC/qLYmOI+6bhyjGnMJ1zYbng5NyReyO0
                dyaYqCMAutGDBcsZZ53yjEOyUSxdXSPK16A8s0HeA4NrI9w8DDtNpaNyjah8DvrpxlfKi1NCNlfgmeg1sWVMm9OL5cqJ1WpGftWt7kIj
                Pkn89TxPWFx3SotQATjeMOch5WSXFsZKJbEvUGFVXfpO75i8B5Qj9y/QYE+m8wslZ81Zdq3BzDlrKmknLXslt7hUsmLO3WK+gBeR8IUI
                JOxrM0PifLeI74IcsrMdHfhep+zEbCI1Q31PaXKYmoNmZ+fTzlrezTurYE9Nzr1HwWmkhhG80wLsBh6H+DOefRZtHtN3Q6Hq/W2M7Vqh
                Wl38phlU+zIuuQvcn+3ms6xB3EX8LMm49NNoFnXjQT77cXSOXvcezJGOvb6/OamL+ehqUuowVYuIB0Qd5uFqWgTXrOFqWgR3ROHotqY/
                WJ8p1omau0QNmUv7GT/NOYr3e+Ktnvi4J96mxGntkowbYm2D31O/KGao/drkNdrF88m49B9Ve2fwmB93TO1dAy6o9k5wUrOqVcakZuaj
                OaSswRR/h0cz03CdHs0Uu4Svzqbg2GjtVdbuJyhnQ8b2tur1z6MUud9tG9zfpanZLJ9Tyek9ZI6fDvl+nDjgrFied1v6+zxnmGm4M54z
                rOP6PWe4dlYs/95exS2wZ8dmX4hvlfzOGUKb+l/pXwZT6vzP+APu4VgmNAoAAA==
                """,
            // Fullscreen quad / Missing bindings - vertex / fsVs (vs_5_0)
            "B40ED5BFDEF4E0E433EF44C805DDFC4039A0833E9FD56357D81FA868C772FC9F" or
            "39E57C2387526C9798973F4DC8E597B8030C5B449966A467F4BCAC5D3EB2E32E" or
            "AADBAFCF2A22A7DB5EA065475D279B134AE016BD844C6318B91CCD119F3DD1F7" =>
                """
                H4sIAAAAAAAC/3OJcHKeeL6loGXV49m/zYpyk33+7mJkAAImBgZWIGUCxAuA+AoQcwAlUoA4yMXVLYUBFdiACNZ//xkYIewgF0NDEC0B
                xApArAHEKkDMA1Xvm5lclF+cn1aioBGkqeDhE+yjEJyRmJJapOCcn1uQmQNkGBroGTJ4Brv76QDVg9zEATULBpihNDs7A0OAf7BniKe/
                H8Pq1av9cehhRNLDD8TBYfEB+cWZJZn5eQzBHq4RIUCxAKAqUSCdxcHAGA9UXiQgAFafzsDA8klBAG6OGdC3RVC+mxCEBok1wdQ4gMgG
                ezsgMzjEMWQKkt3Q4EUBjAykASYG6gAAW/PFdQACAAA=
                """,
            // Matrices and arrays (ps_5_0)
            "4159F90C24A844E3276D8460D26490E8BD031CF8A480A147EE1E73DD6FD978A9" =>
                """
                H4sIAAAAAAAC/5VSTUsbURS9L5OQYFsUQRRxMZQsVKSYEKoLifkyTcCPkBmKgkViE3UkZspkQl24GArupKsu+w+mi6666qLLrkp33fYH
                uHLTjXZ6XuaNjmlf0QuH+955594z894tbRaKF9++jp9enlVf/FpYL/wYSzMiOo8SxZAzQClCdAx8AGrg66WVcgJrrmuSn5cAinke3/xk
                XJNKcW4CUIFpIAk8JD+26d/BBPRW1y7ukst1sKQT4HtIN8X8nAPwKTQv9h4inHXmawLdtkTngHdCujOJ7iP4L8gjQvdZousVzfZaw6a9
                ttmwM8cZcl1XIQX/EiVZJNGrVzdf87rIXbR5yxIGuDMFkFeccn21Y3fJ6EDuMjiw//T/BP2a8dIyu+aerU7XZ9TKqraqageNZstSi+bR
                K6ONRWr+SYqq2rP1OfFuCfHewVsqYj0MaM93ambXsA2zQxuSGvq7Rm9Y+y0bF6hVVjbfo6AGfh84TBDbwniU3/rVj4AWyi/Ukf7+AE/E
                /N4P0uRzZcfX8jmM5Pr+7MrzfofmLz4qtJMiD4kcPrvmcv2UhUmioN4+mxVeQ8AifvO6VvDspn45DXrw/Ka/kw16cp/RAZ9Arwz4TAo+
                JvEJzqMSn8cDPoE+DjxF2zdq+A6c5SyWmp7X34n7ZaE5iIscCfF3jfvqZfEHPfDlj+wEAAA=
                """,
            // GatherRed (ps_5_0)
            "EFB63E275BFA51569B2818769E67DC3B2CE4E3FAC0376E421278133B4B2FC58A" =>
                """
                H4sIAAAAAAAC/3OJcHJ+5hnI92KrYNxRebEDbyMenGVkYGDIYGJgYAXSJkD8BogVgIIhQHwGiINcXN02MCAAUCmDDYjB+v8/A1C+nQGk
                xtAQJCYB0gvEGkCsAsQ8UD01QMzMgAkYobgJai7IDSxA/B8IYPK8QJwenJhbwJAeklrB4JuZXJRfnJ9WoqARpKng4RPsoxCckZiSWqTg
                nJ9bkJkDZBga6BkyrPYMdvfTgZrBAXUXzEyYW/iBODgsPiC/OLMkMz+PwR+HHgZMPSGJRempJQyrVwd7uEYUAMUCgFgGiLM4GBijQMoT
                BMDqIySAXiqAsENDGRhSgXKfFCD8XAaGvkMMDA3OoaIMMDEmBzBlD8Vg4FYHkeOCmmkHdGJwiGPIFGi4IYcnAx4+JYAUswAItb17aAIA
                AA==
                """,
            // GatherGreen (ps_5_0)
            "DD4C37E705EEA528657E810FDD08A193CFECDA99FD3B69A38F303007219BFBE6" =>
                """
                H4sIAAAAAAAC/3OJcHLeJDp9v7Co8PUXk9etTuhXvsrIwMCQwcTAwAqkTYD4DRArAAVDgPgMEAe5uLptYEAAoFIGGxCD9f9/BqB8OwNI
                jaEhSEwCpBeINYBYBYh5oHpqgJiZARMwQnET1FyQG1iA+D8QwOR5gTg9ODG3gCE9JLWCwTczuSi/OD+tREEjSFPBwyfYRyE4IzEltUjB
                OT+3IDMHyDA00DNkWO0Z7O6nAzWDA+oumJkwt/ADcXBYfEB+cWZJZn4egz8OPQyYekISi9JTSxhWrw72cI0oAIoFALEMEGdxMDBGgZQn
                CIDVR0gAvVQAYYeGMjCkAuU+KUD4uQwMfYcYGBqcQ0UZYGJMDmDKHorBwK0OIicFNdMO6MTgEMeQKdBwQw5PBjx8SgApZgEARv9oeWgC
                AAA=
                """,
            // GatherBlue (ps_5_0)
            "122C83A1977EF44AA5EAB230A5A145110386E575458D679AEE1B24E4C826159D" =>
                """
                H4sIAAAAAAAC/3OJcHL+FVnVuErOOPu/jGj80hON0xgZGBgymBgYWIG0CRC/AWIFoGAIEJ8B4iAXV7cNDAgAVMpgA2Kw/v/PAJRvZwCp
                MTQEiUmA9AKxBhCrADEPVE8NEDMzYAJGKG6CmgtyAwsQ/wcCmDwvEKcHJ+YWMKSHpFYw+GYmF+UX56eVKGgEaSp4+AT7KARnJKakFik4
                5+cWZOYAGYYGeoYMqz2D3f10oGZwQN0FMxPmFn4gDg6LD8gvzizJzM9j8MehhwFTT0hiUXpqCcPq1cEerhEFQLEAIJYB4iwOBsYokPIE
                AbD6CAmglwog7NBQBoZUoNwnBQg/l4Gh7xADQ4NzqCgDTIzJAUzZQzEYuNVB5LSgZtoBnRgc4hgyBRpuyOHJgIdPCSDFLABIvp8/aAIA
                AA==
                """,
            // GatherAlpha (ps_5_0)
            "4E2A9EEB69FC2EE0FE09620BEFE825E14B6DAB0ADD817E6A8F477BF6001F5FF6" =>
                """
                H4sIAAAAAAAC/3OJcHLmV9KsCLj5nzO5XF5h6pHiU4wMDAwZTAwMrEDaBIjfALECUDAEiM8AcZCLq9sGBgQAKmWwATFY//9nAMq3M4DU
                GBqCxCRAeoFYA4hVgJgHqqcGiJkZMAEjFDdBzQW5gQWI/wMBTJ4XiNODE3MLGNJDUisYfDOTi/KL89NKFDSCNBU8fIJ9FIIzElNSixSc
                83MLMnOADEMDPUOG1Z7B7n46UDM4oO6CmQlzCz8QB4fFB+QXZ5Zk5ucx+OPQw4CpJySxKD21hGH16mAP14gCoFgAEMsAcRYHA2MUSHmC
                AFh9hATQSwUQdmgoA0MqUO6TAoSfy8DQd4iBocE5VJQBJsbkAKbsoRgM3OogclZQM+2ATgwOcQyZAg035PBkwMOnBJBiFgD/eNuIaAIA
                AA==
                """,
            // Shadow sampling (ps_5_0)
            "B2BDECC68848CDA5D293D2CBDCE67CBE240A7A0A7ADD8FC38A98FAFF474ADC6A" =>
                """
                H4sIAAAAAAAC/3OJcHKOu7416kInwxFdqZRGC0EjVUYGBgYBZgYGViBtAsQyQIEAIG4B4hImBoYgF1e3BwwIAFTKYANisP7/zwBUs5UB
                pMbQECQmAcQKQKwBxCpAzAPVMweqDx0wQsUXAjETA8QNLED8Hwhg8rxAvBJJngsqz4gkn+6cW8CQHpyRmJJfDuSUJqVC2b6ZyUX5xflp
                JQoaQZoKHj7BPgogmdQiBef83ILMHCDD0EDPkGH16tWewe5+OlAzOaD+QHYjCPADcXBYfEB+cWZJZn4egz8OPQyYekISi9JTS4AWBXu4
                RrwAigUAsRUQZ3EwMEZxAJUnCIDVR0gAg6AAwg4NBfIDIHxGKD8VaPQnBYi8OwPDhEMMDA3OoaIMQlAxJgcwZQ/FYMAGNQ9mByNUDUh/
                ExNEvxKK/gZ75Hhig9qPrt8M6O1DqPYigQZ7O6DS4BDHkCnQeEWOdwY8fGyAiUT1xAAAXZyE0hADAAA=
                """,
            // Vertex shadow sampling (vs_5_0)
            "19D8B2378243589CFA0F75075F67AF22FE6E3819E95125C5A61947C3232FA018" =>
                """
                H4sIAAAAAAAC/3OJcHIuijVrWnX7kbPEx8RQ1cst/owMDAwbmBgYWIG0CRB/AWINoGAMEIsAxYNcXN12MCAAUIjBBsRg/fefAaimlwGk
                xtAQJCYBxAog/UCsAsQ8UD01QMzMgAkYoeLNUHNBbmAB4v9AAJPnBeL0sGLn3AIQFZyRmJJfzuCbmVyUX5yfVqKgEaSp4OET7KMAkkkt
                UnDOzy3IzAEyDA30DBlWr17tGezupwM1iwPqPhiAuYkdyAjwD/YM8fT3A+nxx6GHEUkPPxAHh8UH5BdnlmTm5zEEe7hGbACKBQBVgfRm
                cTAwRnEAlScIgNVHSAC9VgBhh4YyMMQDjTISgPDTgd7+pCAAt8OdgWHCIQaGBudQUQYnqDiTA5iyh2IwYIOaB7ODEarGDBiURlB9blA7
                QGJNCsjqGuztgMzgEMeQKdBwR45j9HgiBBjx6CcXAAApStB5sAIAAA==
                """,
            // Loads and counters (cs_5_0)
            "C7A72BA1F52135569C9D31423D769827B7F5A2FE93BE4534D0CE193E4CF94B4E" =>
                """
                H4sIAAAAAAAC/41TQWsTURD+3mZj06glVixViqxSJFIq2UY8FanZJKZQbckmkIOgxaRppe2WmFC8lKCIHnopeFAUpeJB8CKevRjwR3jz
                4MljryI6k53XPluiDpk3O/PNfDtvZpOtZLzvnz+lfrxOZL68f7g59+rGtgKQjAL0w0VSxwJSpFOkmzZQzOby3yiJ8wp09JGdJEXU9zj4
                UXGO63JsmOuZj3SU9AhCGaEcC+E72P4i4ThzHiU9Y+C24MrAzxl4THDLwMekr0MSY4nIM2uKjsMGbkuOxidVGLN7vD8jeMTAzffXS26V
                jgk+0nQU59dR94LWarPWyLQWUJ9tNcvdc7rbC9fdUnt9MO9jadyWGT0VX89K29Hccm2lttpEdT1oVPEOOE58+tYHZYuga0u3G8HdYKHp
                JIvnncKMP+P4i/PVWsPxgpW1pWV6cFMXXEz7V6/HpI7t7D7fL+QqWWpujjaxRf6dGFQlQS2vJbo55TJQGQ59pf1k6Fvib/N1yec7v0Tb
                xtdju/d+wbXkc202u+dzbToN3KTRTJC3SJZjz6lMGXv8QJ/IIMJeNO84fcb3gbZXPgHGOM+a+nP/rPmNxG5+R/LP7suH7IZ1aCOhp96n
                eU+JjYtlLvp2enLpHpjL+gfXiNzNjN0DHnUstB88O9nlh3DxbE8bXHGDk+Ut0D8o84lLTElfOvcSrbwjmNmzkvu/ob/TjuwqH7UwNBDm
                Urx/R3bGca7V/5efZHnPl4nGL10pPaHnAeEzuZXh/00iODjL/6nrJUo4fwNiKyv1KAUAAA==
                """,
            // Typed buffer stride (cs_5_0)
            "9E65F0AC85266E2857E07BF00FE4C8619557137C02C29B6EFFB59984179DE315" =>
                """
                H4sIAAAAAAAC/41RPS9DYRQ+t/VRgrQ1EIPchIEEcRMxiVS/VIJKr0g3adpbJaVSbbCIRWKVMBGTQTT+gcHGIBFTF4OIX2AmPKf3vCJV
                4SRPzsdz3uc9532DcX9gq8Pf//6wZ10cHByVtq8vNSK6dRLVw48AVyjcAY/AAOqxYCi8i5j7XoA6YAygejPAxbjGPYbBtU5AB/qAXqCF
                bLsCHHKWdT5gJDHjpgavuFbgXrha55kvAw0C7VufwpKZTGQTeX8xTUsLVrLio8UCwoq3WSqVytL/JhpsTt5Fs+M6mXNEcjWH8r2hrLVq
                rRUotZnLp6hE1A49aa5hg6BmlpP53EYuXdD7Yv16ZNqc1s1MImXl9UBudX05i8AYHjJoypycdck59tGq3IyE4hHozeEnY8hXXKTFXRh5
                3V3pCQbxV5Jrkp9w/uT54k/JztUbLmJdLzbOwPM7HKP8/W1HcfUz2foOX439iPb9RLtOj4e80tcAvfCO+wf/SvZciue4m6iR6/zm4Tb7
                DHvmeoialGazeM3HMVGXaJ1jPq/s0wwVTWZU/We47lX2r9zbZt81DilzfmL+UN7WKfuon3RU5b+Zoyr/q/8/xpqfQiNVC8gDAAA=
                """,
            // Clip and cull distances (vs_5_0)
            "B366201814A196545CF2C259BC4AD6917B7FB7CEA7407FEF32D049F36F7C2005" =>
                """
                H4sIAAAAAAAC/3OJcHKuWj5p2debUZacPD8+NBtxljIyMDD8YGJgYAXSJkC8AIivAHENUCIGKB7k4uqWwoAKbEAE67//DIwQdpCLoSGI
                lgBiBSDWAGIVIOaBqvfNTC7KL85PK1HQCNJU8PAJ9lEIzkhMSS1ScM7PLcjMATIMDfQMGTyD3f10gOpBbuKAmgUDzFCanZ2BIcA/2DPE
                09+PYfXq1f5APSA3s0D1ZEDVMSLp4QfiEiibCSoOlgc6sAXJfJg4D5AxBc1uJqj64LD4gPzizJLM/DwQ2zkns8Als7gkMS85FcwvzcmB
                80NcI5z9/YNcQO4M9nCNuAE0IwBogxmQzuJgYIwHGlkkIAC2Ix3ohU8KAnC3g/hGQD4j1G4Q/xCUD3JPKpACyTNB/MwEEgeay1rEADHD
                TQhCg8SaoGKMDiCywR4kBrPLjQ+hDmb+MiQxmBvcBFDFmJDE7IBGB4c4hoDCjB3qfnASQUs3jAykATYG6gAA6axqefgCAAA=
                """,
            // System values (ps_5_0)
            "7FBEEEE33D6EF2D3583BBE27C09422C7982B6A0BAC8E4BD680904B2D4F7CFA8E" =>
                """
                H4sIAAAAAAAC/5VSz0sCURCedZVMpKRTeIglPNgl2gjrEP1w1RQsxRXxENSmL91QV1aRjtIt6BQdugTdOvgPeIwOQbf+Cuso/QM2477N
                DSLqwbcz872Zb+a9t7FiVFEGV6OX9+e3yLVcCUmvdwIAHIoAHrRriHvEMZJ9xKMLIBeLJ8rwfW3SxzMagWD5uZgsk51HSIgwIoTw8/x9
                vWQaLeO0LYVzS1IyraYltaqVmSkpRr2p19CRV5ZlSKl7B32wZvEiuo6eIrezfot3OXg6g4ifS85NcY5yBHRuOT9t53L+gfM+B+/Cony8
                qGQyuRiohaOsqdf1tt5hqXGYaiVMo9FOaCVGoarVmzWWapTZOfR6GZw/y/vS/Bs/zY+IOnjqO8IlzAAJ5jWzwtrkKUaHmVqFoa6ajBcp
                kbR3EGdeEE4CID4FAmMN8ufQJ62SF9zku/g92LHIz0/xIo/p3AxH+5AsHUajDwGqaElrASXmwNrzcc0gry3gM33tcbuOLS6kSf74nmlg
                6G7bORGsW+U5g+CEizrqBItzC0OrnuItNGp+N3/jeF/7rcERC/C/Zf8/v9X9RfMT3gc7rlwDAAA=
                """,
            // Missing bindings - pixel (ps_5_0)
            "5893545895A562F25E1B4B47740F4B45F04DE68AF36A146E6DC60201A3B4FBA0" =>
                """
                H4sIAAAAAAAC/3OJcHLmZD+u1BtlOfO7jK/sO6tFeYwMDAwezAwMrEDaBIinAAVOAPEfIF7DxMAQ5OLqFgFkg9QdAGKgUgYbIGZg/f8f
                JGjACFJjaAgSkwBiBSDWAGIVIOZhgIA5UH3ogBGKVwAxEwPEDSxA/B8IYPK8QLyZATuA6ffNLC7OzEsPTswtgLFDUitgTOckhtWrV2+G
                qr0BxALohkDFQG7ggfJhboDRJZl5JQxpOfmJJSZALcxAzMKAC7AygtyUXJRfnJ9WoqARpKng4RPsoxCckZiSWqTgnJ9bkJkDZBga6Bky
                eAa7++lAncEBDT+Ys2Bhxg/EwWHxAfnFmSWZ+XkM/jj0MGDqCUksSk8tAQZAsIdrBCicA4BYC4izOBgYI4HB7danALcvCqQ9ARI6ERJA
                DxZA2KGhDAypQLlPChB+BjCoQOpdGRj6DjEwNDiHijJ8goYqkwOYsodiMHCrg4Y41GwLoLNhZrnxQek+hC/sgM4JDnEMmQL1DyNafKNF
                Hc60QSsAAHOO11BIAwAA
                """,
            // sampleCPs (ps_5_0)
            "5BC15591A0D2D79AD7DD6ACA9FF493E6E3008643FCA94BAF5D8A62B4F95D8A8F" =>
                """
                H4sIAAAAAAAC/3OJcHL+uTlv4cdF7w01uZJU6mbn8TIyMDBMYGJgYAXSJkD8AYhVgIIRQPwFiINcXN22MCAAUCmDDYjB+v8/A1C+kwGk
                xtAQJCYBxApArAEyA4h5oHpqgJiZARMwQsUboeaC3MACxP+BACYPwunOuQUM6cEZiSn55Qy+mclF+cX5aSUKGkGaCh4+wT4KIJnUIgXn
                /NyCzBwgw9BAz5Bh9erVnsHufjpQMzigbkO2FwT4gTg4LD4gvzizJDM/j8Efhx4GTD0hiUXpqSVAi4I9XCOmAMUCgFgViLM4GBijOIDK
                EwTA6iMkgN4qgLBDQxkYUoFGfVKA8DOAXgfZ5Q6MhkMMDA3OoaIMQgwQOSYHMGUPxWDABjUHZjYjVI0ZMPhgZrJB9dsBpYNDHEOmQN3O
                iOR/9HggBBhJVE8MAABELc+fkAIAAA==
                """,
            // numericPs (ps_5_0)
            "07E2F4D3AE510B1F01DADD052F09484CD6189FD26624CE5CCA753BA078990173" =>
                """
                H4sIAAAAAAAC/51UzWsTQRT/7camMQiWKmLTIEOpUEuRpoYcpLQ2X6YQY+hGqSeNZttGkmxIN2hBNNSCoCIeRKjevHjI0V4EQY8eKvov
                CB4UwYN48CDEN8xsss3HRhz28d6893ufMzvR5XDE7/qeeL94P/n56e/Q85D5SgHwxw0MEA8S7ajAVyK/C7hC+qVoLH6T9vThIQSfJcJA
                owFyTqscEwhw3VEiRjRBNE50AGLdgohP4bgLPFKvSNpC92XZVzMbZT03g1S1GLmKen1Lxnsj88GWh+N/Ka0cLh5fEfKQrP+x3Ddo2fmO
                IjD7JO5dD9wX0h/+B9w3RcykH+4H6f0SBwdcdQErBSNrBmkGCnWmND061z2KUaWBIXfDqORQBw4RXumJf83xUb2EajhvoprO5qbhV4XN
                I+ufUrvXNR4r6EW9ZIrqZiBqU3vmOk6mc/lrFWPdWDHZxNIJlkhqSaatZXN6hUWMYjlfICEwfTKARe1sasp2b5jtbrikfJBIu3g5bazn
                zbxRwvkePuj0yWQrq7pJ89QSseVZMqZJ/5HougfKJTqS+CPhzbt5wY+oPNSciU7hfjKxXyMIz5cCvMMQOnyiTY016/XZZJIGLZxXcuWM
                mOkGHZ8aQe3u9gjGpO3IbcG5n6Xz2fxUEbcZ09cW+wKVbPlN2urgvscc4rr6xOW2MdbZB1CbH6VfviJ18c3WKZDkbepVwVXR+x3uaPv/
                HfNatsk2G/1LbquX07U9ebv2yGfeN1ePHk/RXIfb5mrZP+zuzgW7zN2yP9semYdD3hBr9WH3dfJ5CTxovzs8l3XW/MVwyzvsFIeGNRju
                3vPbED2/m2zvHOZI1DILmSe0G5V3y7pjbvle77fp4fDm25faxv93/QU1nXzt/AYAAA==
                """,
            // resinfoCs (cs_5_0)
            "1C74990BE3021331FAB9F6A6A8EF5EC3A18CA1B6A20DEEFFBD1B8A39C30C46B2" =>
                """
                H4sIAAAAAAAC/5VS3StDcRh+zrGxSfIRRtJpUXNBJhcuJPZlakw7VrtdNhthmklupCg3LlzsRkQrouZPcCXJP6FcunCj5kaK9935HY6T
                Fm895/163q9zji/m8Z6Wii/1jra07e2u5/rp/EECcFAFWEkPEXYpkCecEUoyEPH5A0GymXdFICpGCLCqXg4qEnPcbo45CArBRegm1EGT
                Y0INoRpaH10kgQJBhrYD+x8keo5jF6JWr7eY6lOR+AZSnvX5QaTC67kyn+O3Bi7v/Sxsi5j3LnyeZ9Td/qXkcnIlh8RGJptAEWimfsbN
                f8orYWphLptZy8znFFekVwmG1JCipuOJZFbxZpZXF5bIcA/0uzGpTkzbRB3rsMlXg/4Yv+8ZujxC/qINUoHXX20oc2I2Wp9s3iYaBU74
                nMfGr7vSdBrnjsiVDO9oE9i7kbG9c9iOJmi9Alua5pwH2PZGW+AUudYtbUYXfTqd3yF0rdB9wL65Th77nqkjIHoNUy+nqZc0xs97Tyd9
                anOu0uxLwN4k7tZ6fGudM0ohdXZ8Nk+2/Zd/TzbYlUT6Z/wvwrWfJDWQXZADAAA=
                """,
            // cullVs (vs_5_0)
            "A0E9399CBDD29590591D70777F94B17B8C8EC2F178F1CDDCAE68597E3001458B" =>
                """
                H4sIAAAAAAAC/3OJcHJmej3/xp19B6+ct522MOtWqR0jAwNDCBMDAyuQNgHiBUB8BYgNgBI7gDjIxdUthQEV2IAI1n//GRgh7CAXQ0MQ
                LQHECkCsAcQqQMwDVe+bmVyUX5yfVqKgEaSp4OET7KMQnJGYklqk4JyfW5CZA2QYGugZMngGu/vpANWD3MQBNQsGmKE0OzsDQ4B/sGeI
                p78fw+rVq/2BekKA4kxQPRZQdYxIeviB2AXJHGaoPCMfA0NwWHxAfnFmSWZ+HojtXJqT45JZXJKYl5zKEOzhGtEAVBcAVA1ySxYHA2M8
                UHuRgADYrHQGBpZPCgJw+0B8ISAfZrcZMJSKoPJuQhAaJNYE0+MAIhvsQd6C6eMSQJZjsLcDMoNDHEOmADksaOHBiMRnZCANMDFQBwAA
                mBBHjVQCAAA=
                """,
            // hs (hs_5_0)
            "2CD10E28E6D26D0D932F91286A93AAF47013EE15FD0D3945467C18EF60F2E895" =>
                """
                H4sIAAAAAAAC/5VSPUsDQRCdvVMTggkxpkh5hUUEEa9QLESi+daYhOwhAYsQ8mEi6sVcsPYHWASMEQtBRbC4ysrGHyLkzzjj7eFeGnXg
                3e57O292dvdS1d0kvL+aD2/jyf7zXnCiPrUZAFRVgDkcNxEviE/EPC48Ij4UgEoqnWmCN7boM8tzwJx5JaXrNMYQGiKOWKI6Iv+g2+ib
                ltkeaPHKspYr8ILGO/Vmq68lzbNe9xQn+tqqDnmeLa5gPvXlF7XcUMXo8wGUSzxv5EtFsG279BeP3+spJ3n2GvUZ4emIvKDkYSFHZ5LO
                JF2RdEXol8IbEroqdH5YM1qWlak3BmafWP7c6jZbkmbbPJeuRnGDMrrS6LtA600M2AhxGwY29gO7w/kJjusxZw+MhPdlElP8ysMtrHmP
                7VJfNWq7x+AYryGihb/XFxAup7NGJE5nXHTuSqG1I8lH9TaIg8MDWBe5L6INIeBqw5/5NvZBvbi1yR91asy6nDmdJyiXGzvGiH458Qaq
                eDs5FPhfqFM88Euu+/7T+3wB05vlw1gDAAA=
                """,
            // sampleA8Ps (ps_5_0)
            "B23929E8E100B6B470196CCD836E6CFB3D84EA7AABD004AFF8646E4C30E622BE" =>
                """
                H4sIAAAAAAAC/3OJcHL+ZWgoWJheMnkN29vcs1ttbzEyMDAUMDEwsAJpEyB+A8QKQMEQIL4CxEEurm4bGBAAqJTBBsRg/f+fASjfzgBS
                Y2gIEpMA6QViDSBWAWIeqJ4aIGZmwASMUNwENRfkBhYg/g8EMHleIE4PTswtYEgPSa1g8M1MLsovzk8rUdAI0lTw8An2UQjOSExJLVJw
                zs8tyMwBMgwN9AwZVnsGu/vpQM3ggLoLZibMLfxAHBwWH5BfnFmSmZ/H4I9DDwOmnpDEovTUEobVq4M9XCMqgGIBQCwHxFkcDIxRIOUJ
                AmD1ERJALxVA2KGhDAypQLlPChC+BwPDhEMMDA3OoaIMMDEmBzBlD8Vg4FYHkYOZyQhRw2AHZAaHOIZMgYYfcrgy4OEzkChPLgAA3uvI
                hXACAAA=
                """,
            // cubeSamplePs (ps_5_0)
            "F0BF5CF7FC98C6C41942D29B2EAFB9AC58428E66853627311201CA933320E7BD" =>
                """
                H4sIAAAAAAAC/41Tz0sCQRR+q66aWC1FEEW0REFBREYQVKTlj7Yok1ZDhChL041sRe0WIXbp0kXqP4ggvHTo3j/UqUNXe+PMuJum9eBj
                3r73fW/fvJkJxDf8b4mXx6OwPWA/3L4dH6yuCADgswGIuC4iPhAyBqOIJyvAfiAYegXDLIhV4oj1OiDnDgjH4yGxYaJFTCMmEW6muUZY
                od0EhgqrS3roQdTReL4XkVGTuTxk/FcnadjVTgt6UT8rydP7M7Kyo+7IajaZShdkv57LaxfoeObnPLClboZnWQ0n64vX5L30o6MeHEX0
                olbS9EvY66ABswYammiykEmXoFZTlWBcweYjGK8izp0gJAj9WGrw4/Nggzz1YzGAlAy2BUlq9pJG7qdMv7M4BjKHURzFANCYi3Fxno5m
                jK2Cj/Y01SEn0j04JjrnXJ8YI33YWc7io31Z2J7xasASbrvA8geiwTOs/G7Eyl5zBrVurv3qp/9q0Tb4IYvUxn92tfLpfzrxSW8tfG83
                vh3MfKO2mT+G86sw/ohknnvZK5hyy/AzpwDcVwQo+2NDwM+X1wzd0JXfEa5dQ7kaXY8+oN/HzoC/OYGdBX8z3ey3vPgP3V/2DcUbrxpA
                BAAA
                """,
            // tex3DSamplePs (ps_5_0)
            "85D3F2CFCF905168B18C44A038EA3B54FE71F2C6DD92AA6E38EDBAABE0DFD311" =>
                """
                H4sIAAAAAAAC/3OJcHIW9r3NdLti9qz8cwuvl/T8mcfIwMBwgImBgRVImwDxGyBWAAqGALEKUDzIxdVtAwMCAIUYbEAM1v//GYBq2hlA
                agwNQWISIL1ArAHEKkDMA9VTA8TMDJiAEYqboOaC3MABxP+BACbPC8TpwYm5BQzpYfk5DL6ZyUX5xflpJQoaQZoKHj7BPgrBGYkpqUUK
                zvm5BZk5QIahgZ4hw2rPYHc/HagZHFB3wcyEuYUfaGlwWHxAfnFmSWZ+HoM/Dj0MyHoYwHpCEovSU0sYVq8O9nCNOAEUCwBiIyDO4mBg
                jAIpTxAAq4/QYGBhKICwQ0MZGFIUGFiUBATgbkkFqv2kAOFnAIMBJCbLwMAuxAARk4KpdQCRDfaMSHJcDKhyHgwME5wYGRqcQ0UZYGYy
                geUY7CE4AUQzuNVB5GBuhJljBzQqOMQxZAqQzQJ1HyzOGdHiDB8gJE8uAACXFjq2wAIAAA==
                """,
            // gs (gs_5_0)
            "60175C73BE809F466F6BD3FB018489FB820D7AECEED6C0C696D36A06B699E26F" =>
                """
                H4sIAAAAAAAC/3OJcHIWjF7Xnn2kfeuLnbIneB//EWFkYGDIYWJgYAXSJkC8AIivADEPUOICEAe5uLqlMKACGxDBGuzOwAhhB7kYGoJo
                CSBWAGINIFYBmQFV75uZXJRfnJ9WoqARpKng4RPsoxCckZiSWqTgnJ9bkJkDZBga6BkyeAa7++kA1YPcxAE1iwHKZ4ay+fkZGILD4gPy
                izNLMvPzGPyD3U0NkPQwQO3G0MeAqi/YwzViD1AsgIGJQR9IZ3EwMCYCffVJQAGuB6Q/VoKBsR9sjCBYLEaDgTGdgYHlk4IAXE0cAwMT
                SI8ZAwMbTNxNTgEeXqVI+tHVMBKhhgmLGjug1cEhjiFTgGx2pLhhQosrRgbsgJmBOABSx0qCehgAAAcMZilsAgAA
                """,
            // shadowAllPs (ps_5_0)
            "A49BE0CA78D2387A00BC3923CF3C6FE5371360216BF27C91742AD0D2C40B05D9" =>
                """
                H4sIAAAAAAAC/3OJcHK21nng55ndU2Qdc/vquikHJBkZGBhKmBkYWIG0CRDbAAUKgHgJEN9gYmAIcnF1YwApggIWkBoQg/X/f5D4VQaQ
                GkNDkJgEECsAsQYQqwAxD1TPHiBmZsAEjFDxg0DMxABxA8j8/0AAkwfhY0jyrFB5RiT5c0jynFB5JiT5dOfcAob0YKMUMOFYVASknUuT
                Uhl8M5OL8ovz00oUNII0FTx8gn0UgjMSU1KLFJzzcwsyc4AMQwM9Q4bVq1d7Brv76UDN44D6E9kPIMAPxMFh8QH5xZklmfl5DP449DBg
                6glJLEpPLQFaFOzhGqED1BAAFPcG4iwOBsYoDqDyBAGw+ggJYBAVQNihoUC+A4TPCOMbQPhMUH4q0KpPChD17gwMEw4xMDQ4h4oyCEHF
                mBzAlD0UgwEb1HyYnYxQNSD9TEwQ/UoE9DPi0N/ECNHvhKK/wR45XbBB3Y+u3wwYxU0KyGIN9nZAZnCIY8gUaPwjpy0GPHxsgJlE9cQA
                AEb8iqh0AwAA
                """,
            // writeCs (cs_5_0)
            "79A714321825F15A9209E7A68E39481F7D771E834927C0815D7550F8BCD7C36B" =>
                """
                H4sIAAAAAAAC/3OJcHLO08xeHJbx5TiT76E3t8LKyxkZGBgSmBgYWIG0CRDbAAV8gDgGiI8AcZCLqxsDkAapS2GA0DZAzMAa7Azi3GAA
                qTE0BIlJALECEGsAsQoQ8zBAQAwQs0ExSL8AVJwRitP9S0sYVq9eHQPl1yCpYQbiJVA2SAzoVIYtUP5/IECmVVxzUnNT80oY0nLyE0tM
                gGYxAzELAy6wFoh9M5OL8ovz00oUNII0FTx8gn0UgjMSU1KLFJzzcwsyc4AMQwM9QwbPYHc/Dqg+EO2Pxg/2cI1IANIBwJAEhUMWBwPj
                PAag5Q8E4W6fDeQzIvl7BTCIPkHlGR0YUGgmMN1gx8DgYA9kAHGDPZDDGBziGDIFGg64ACMD/QHITgBHzg/sYAIAAA==
                """,
            // readPs (ps_5_0)
            "B7927E4F2770A8C8A64826FCD2DE2489BF0059AD1F1F2C460480E53DA3E927A0" =>
                """
                H4sIAAAAAAAC/3OJcHL23vuM/9RbZ/Xqs0ZWEx1XRjEyMDDMYWJgYAXSJkBsARTIAeIFIAmgeJCLq9sfIBPETYDSNkDMwPr/P4hzhQGk
                xtAQJCYBxApArAHEKkDMwwABMQwQ89mg+gWg4oxQnO6ZB1YDYlcgyTMD8QIoWwDiHIYNUP5/IECmVVxzUnNT80oY0nLyE0tMgGYxAzEL
                Ay6wEoh9M5OL8ovz00oUNII0FTx8gn0UgjMSU1KLFJzzcwsyc4AMQwM9QwbPYHc/Haj7OKB+hLmfGcrmB+LgsPiA/OLMksz8PAZ/HHoY
                MPWEJBalp5YwrF4d7OEaEQEUCwBiMSDO4mBgXMQA9ESBADwMUoHaPylA+MsZGLqZmhkammdKMsDEGB0YUGi3Ooi4HVAoOMQxZAo0HBmQ
                /MCAh89Aojy5AACEjvqInAIAAA==
                """,
            // greenPs (ps_5_0)
            "72E03B543FC6A991688F098E9FEB7993191A12BC745827362E1872C457A01430" =>
                """
                H4sIAAAAAAAC/3OJcHI+adkbPFcs5sL+vJUxJ49G3WJkYGB4ASRYgbQJEC8A4itAzAEU8wHiIBdXtxQGVGADIlj//2dghLCDXAwNQbQE
                ECsAsQYQqwAxD1S9b2ZyUX5xflqJgkaQpoKHT7CPQnBGYkpqkYJzfm5BZg6QYWigZ8jgGezupwNUD3ITB9QsBiifGcrmB+LgsPiA/OLM
                ksz8PAZ/HHoYMPWEJBalp5YwrF4d7OEaAXJvAFQui4OBMRWo/JOCAFi9GdAoGJvJAWZagz2MtgNaFxziGDIFJI9kHyNaOKHzCQFS1eMC
                ALOmEHfoAQAA
                """,
            // redPs (ps_5_0)
            "B707461CF5233EA2926C21BF405D57AAD12F5AAC4C74DB5E3AA8E11148620607" =>
                """
                H4sIAAAAAAAC/3OJcHJ2YXzSOo3h5oS4SbXyrZtfJzEyMDC8ABKsQNoEiBcA8RUg5gCK+QBxkIurWwoDKrABEaz//zMwQthBLoaGIFoC
                iBWAWAOIVYCYB6reNzO5KL84P61EQSNIU8HDJ9hHITgjMSW1SME5P7cgMwfIMDTQM2TwDHb30wGqB7mJA2oWA5TPDGXzA3FwWHxAfnFm
                SWZ+HoM/Dj0MmHpCEovSU0sYVq8O9nCNALk3ACqXxcHAmApU/klBAKzeDGgUjM3kACIb7BGmNtjbAa0LDnEMmQKSR7KPES2c0PmEAKnq
                cQEAfbjfTegBAAA=
                """,
            // SimplePassthroughVs (vs_4_0)
            "C96DE29B1B43B4439D57CC7DD29DBE9AC16415D2F28F8144CDCB7A8293B7D4DE" =>
                """
                H4sIAAAAAAAC/5VSv0vDUBC+11epg2hbHB2iky5iRcRB1LZpbKFtQhK0glCqrW1ATUmDLg7SWRycnV2yOvhnuPpfiJOTepdeJWgLeuG4
                H9+9733vvai1XL6Wmr97ONg/erdbevPlWQoAWJMAExTRX9FVbN6jP8UATLWgPWKP5lSOc+gQ//ik4gbTTRhtgt1oearXuAznqD5E34nM
                +Ryph1vCFdftykUXgiCQICGO39AqzrHn9twTX1k0l5Ri2SorVqfRbHlK3j3rOqeYZFaWM1Cydqtl5pxE34jsKTkmEgDZH33SKDExdKtk
                l/Qq2IVaXtdNFcXoyGmM4BQRzhm+q1+cUwDWXt1we47vuOdR2sAqquasoDsQUMDZA7xh7VYJ19PJ67jcSybDmvJVzImzjfCbkvzW0CJM
                GWAdlElxHZ/Xg8GMlh5E6vW5J8LHuN5O4ZHSzKVNc2QNZIQvjMEF47kxeIzx/hhcsqahdo3Pt4XUlp21fb5vwVri7NF/7T8m/zj4BXhL
                qUY0AwAA
                """,
            // SimpleAlphaPs (ps_4_0)
            "30953E181818F52CEF793FC548E802C9DF30955093A89AD9796E9783267D85D3" =>
                """
                H4sIAAAAAAAC/3OJcHL+P52xuCGqYeaknRWhqwJqHjEyMDAsYWJgYAXSJkB8AYg1gIIxQKwBFA9ycXWbwoAAQCEGGRCD5f9/BqCabCAz
                BoiZGTABIxQnQfWB7GAB4v9AAJPnBeL04MTcAoZ038TMvJDUCgbfzOSi/OL8tBIFjSBNBQ+fYB+F4IzElNQiBef83ILMHCDD0EDPkGG1
                Z7C7XwDUbA4gtkCyF+YefiB2QXITM0weyAgOiw/IL84syczPYwhxjXD29w9yYVi9erU/0FwdqDqQuQpo+mHmAvWHJBalp5YANQV7uAQd
                AYo5ALEhEEeBlCYIgNVGSAC9XQBhh4YCw0OAgdlIQABsfipQ3ScFiFwG0Csgv7gyMHB+YoCIuUHVudVB+DAzgYBdiAEiZwVVy+gApvab
                AYMaZqYbH4Q2hKoHAS6oPqh6YBywMHNB5eyAwsEhjiElQDYbNGxh8c6EFre4ACORYtgAAEl1F62kAgAA
                """,
            // URP opaque blit (vs_4_0)
            "B5C4AC25DC99050B1F43317744C66585F28C67D764697244AD3DDB847BB45E35" =>
                """
                H4sIAAAAAAAC/3OJcHK+uUQ51+7/vRq/KY/cwpTdwhgZGBjOMDEwsAJpEyBuAOItQMwDlAgAige5uLq5MKACGRDB8u8/AyOE7ZuZXJRf
                nJ9WoqARpKng4RPsoxCckZiSWqTgnJ9bkJkDZBga6BkyeAa7++kA1YPs5ABiBah5bFAxEGAEMoLD4sNSi0pSKzxdGPyBegKA4kxQPRYw
                dUDMDGXzAzGyG5lh8jxgswLyizNLMvPzGEJcI5z9/YNcGFavXh3s4RJkA1TkAFTpD1SbAPSRkIAA3D3pQP4nBQG4XalA44yAfBA7A+gc
                EK3JwMAuxABRwwXVy+gAUc+ILMeAkAP5IwwY3OhyRgwMnEIKmOqBwAFCN+wHmemExT6YmUpQOS2EmVxKUDOlGAQaHGFhh2quvRlQL8xv
                blC9QDGOQ1C9TA5oCQCoxw5oTHCIY0gJ2L2I+GOGxhUjEk0KYEKjcQEA5poftMwCAAA=
                """,
            // URP opaque blit (ps_4_0)
            "A1EC3D613C239EC940F97AAA6448A8112103649976229CE5716FD71197B9A87E" =>
                """
                H4sIAAAAAAAC/3OJcHK+cn1vYooJL5uN9KTzOgmVmYwMDAxvmBgYWIG0CRArAAUqgHgNEBcAxYNcXN2eAMVB6gqAGCjEIAPEDCz//4ME
                9wCZMVBxkBksQPwfCBigeniBOJMBO2CE4ninnMySkNSKktKiVIaAxKLE3GKwHpBcBxALIOlZAKUFoHaugfLjg5OLUlPzgjOrUoH6mIGY
                Ba7HNzO5KL84P61EQSNIU8HDJ9hHITgjMSW1SME5P7cgMwfIMDTQM2TwDHb3C4CaywHEFkjuZIay+YHYBck9zDB5ICM4LD4gvzizJDM/
                jyHENcLZ3z/IhWH16tX+QHN1oOpA5iqg6YeZC9QfkliUnloC1BTs4RIEClsHINYH4khg0Lr1KcDdEyEB9GABJGRCQxkYkgQYmI0EBMBy
                qUBjPylA5DKA3mGE+IXDCBqSblB1bg0Il0gDow8uD6XNgHoOQdlMDpjxp8vAwA6zx40PStdBaDugM4NDHENKoOmCEaqHCYnNgMbGlUaw
                8QnpAwDp23iq7AIAAA==
                """,
            // sampleCube (ps_5_0)
            "5B276B0057801ACB23778668435B19D759CC8E0B2AADBEC8CC666430B57D348E" =>
                """
                H4sIAAAAAAAC/52Rv0sCYRjHn/MHGBQ5FDhe4KAQ4YFDRAR1ehlYinfG1VKXnXahnegNTSHS0FRLY0MNTi62N9VQS/9Df0JE4Gjf897L
                IyqoBz68z/v8fp83pa6IlfvnePsu+PjwfquW+r0IR0SLfqIgziQ4g+EFTPmIrkEhlZayuNtxPeC34wEFBwPbGOXsGEGwbRHAgxiIgnFy
                5IrlfRWOcQN85MwwBgYQ1z8BOvS9uPmyVquToh8Plaou7lG322G+JxD25LyyM8x6DoM8Pd0zrzW0WpPKVVOzkqjH4QUcBegn6YN1o9Qw
                m2bZ4mOFOJ/JyllePtD29QYvmrW6UYUiJOYEWpNXN/KsfwjMe97j7mkSpDz1/R6/vLmTN5uGZZhHpKRVMZcrpDBiN4e6sywuxP7Cm+/W
                Rb6iNSq6hSQ5k1ZP7feCGXAYIm6LKCCd858zbdvpu84W1QSWUHf0YpFIh++Nd+4Zoos2Ry2xOE2uTWqPppBO2E+wWgutkW8JrWRlWbl0
                /8WzE/rlTn/0/1c+AD+WISc8AwAA
                """,
            // sampleCubeArray (ps_5_0)
            "91DB881D4908421F18939B3AFACC7D2C42B385E79AAD52AA96E9006D9A7DA456" =>
                """
                H4sIAAAAAAAC/3OJcHJe+6hjI7vt6cn655Pl3t46coWRgYEhh5mBgRVImwBxB1DgARCLMDEwXADiIBdXNx8gH6RuAxADlTLYADED6///
                IEEVRpAaQ0OQmAQQKwCxBhCrADEPAwTMgepDB4xQvBCImRggbuAC4v9AAJPnBeKlDNgBTH9wYm4BQ0hqBZiRk+qcxLB69VKo3AkgFkDS
                8wFKC0DtBCtCshNGByQWJeYWM6Tl5CeWmADNYwT6gJGBhQEX+A7EvpnJRfnF+WklChpBmgoePsE+CsEZiSmpRQrO+bkFmTlAhqGBniGD
                Z7C7XwDUfg4gtkDyDyyc+IHYBcl8ZiT54LD4gPzizJLM/DyGENcIZ3//IBegE1f7A83VgarjgMYFsn6YuUD9IYlF6aklQE3BHq4RW0D+
                BWJdIM7iYGCMZGBgcetTgLspCqQ9ARKKEQHAQCiAsENDGRhSgXKfFCD8DKCXQOrNGBjYiqCh7taEcAVQnLUJKs7oACIb7D0YGPqamBga
                nENFGWDmuPFB6TpozEHttmpAmGUHNCI4xDFkCpDNgohGOM2Ag89AQJ6JgToAAFA/rh9sAwAA
                """,
            // sample2DArray (ps_5_0)
            "96DD25879FF45656B23C1AB24215EA911C0C8560A20FBE7E40FE013BAE9379DA" =>
                """
                H4sIAAAAAAAC/62Sv0sCYRjHnzstJIpuKGi8wUEhQiUiIqI8NQNL886wljrrzBPt5HRwCscmWxpbgpxcpL+gsda2oKE/IVoiGux73nt1
                SDX1wIf3uefX+zzvc7F8VDL1h+Dj+f32R7lz7b1573FE1PQQjeCcB2cwPIMpnugJZGPxRArfVlwPIJSWAY30+5bRz1kx4bBlmwEiCAA/
                GCdbLlnesHCMK8CT3YNFH+L4J0CHfhYnX1arNVK05kCpaFKBut0O890BwZXzwk6B3TkIct3pnBnVVKt1KlYMtTGPehwm4MhLv8kb2NQP
                TaNuFBtiIBsUkyk5Jcol9UgzRcmo1vQKlHBoLkwb8vpWht3vA4uueZx3mgQxV32P44ci7+xnjLre0I0TUuJ5KZ3OxtBiN426syzOx3bh
                znfqIl9RzWOtgSQ5Gc/fWvOCECj7iNsl8iba4ldPe1b6gf2K+VU8Qs3WczmigkCeiCAM4jTEvYq2r4TxLNsCVhphG0iwONhGo8w21vru
                MknU5nlqSblpcuokeHaesi2yPpZceStoU1bWlAvo3u+V2vsd+l/+kmE/T/8jnz8Q4LF4AwAA
                """,
            // Cube array comparison (vs_5_0)
            "A20855AFF9D43DD7F14DDC35F926A15A03D514EC30DC1DFE32463D5FCFAD11B3" =>
                """
                H4sIAAAAAAAC/3OJcHL23hgk5v6czTbYR4Enx6OtgpGBgWEBEwMDK5A2AeIfQKwDFEwAYhageJCLq9seBgQACjHYgBis//4zANVMZgCp
                MTQEiUkAsQIQawCxChDzQPXUADEzAyZghIq3Q80FuYELiP8DAUwehIMzElPyy4MTcwugTOfSpNRiBt/M5KL84vy0EgWNIE0FDx+gl0DS
                qUUKzvm5BZk5QIahgZ4hw2rPYHc/HahZHFA3ggAbVAxmV3BYfFhqUUlqhacLgz8OPYxIfuGH6AnIL84syczPYwj2cI2YAxQLAKpSB9JZ
                HAyMURxA5QkCYPURAQwsDAUQdmgoA0M6MIg/KQjAzXVnYJjQxMTQ4BwqyiAEFWdyAJEN9sjhxgY1A2YuI1gNg70Z0KmPUPQhgwZ7O6DS
                4BDHkClo8cGIJV4IAUYS1RMDAPD5Ap2gAgAA
                """,
            // Cube array comparison (ps_5_0)
            "4AF3BC47249150C2D4FF2274BDF8AD16FD593F1385FDF9DD9C3A0E247E9CF3D4" =>
                """
                H4sIAAAAAAAC/3OJcHIWym6do25lWDBvr2Ch66zXuowMDAxrmBgYWIG0CRD/AGIdoGACEAsAxYNcXN32MCAAUIjBBsRg/f+fAahmMgNI
                jaEhSEwCiBWAWAOIVYCYB6qnBoiZGTABI1S8HWouyA1cQPwfCGDyIByckZiSXx6cmFsAZTqXJqUWM/hmJhflF+enlShoBGkqePgE+yiA
                pFOLFJzzcwsyc4AMQwM9Q4bVnsHufjpQszigbkS2HwT4QfaExQfkF2eWZObnMfjj0MOAqScksSg9tYRh9epgD9eIFUCxACDWAuIsDgbG
                KA6g8gQBsPqIAAYWhgIIOzSUgSEVaNQnBQg/AxgEILvcGRgmNDExNDiHijIIMUDkmBxgNjfYw2g2qDkwsxkhauzNgMFYBDWTDaofJNak
                gKyuwd4OyAwOcQyZAuSxQP3JgEQz4OAz4IhH5PRBDQAAaCJXLawCAAA=
                """,
            // Cube array comparison (cs_5_0)
            "E71AAF25F19B68FE56EC9E536C29DAC88D2C289BB5C479505BCA7B7A2B4374F3" =>
                """
                H4sIAAAAAAAC/3OJcHIOsUiO4jv5aFXvlWvSXREN6xgZGBh2MDEwsAJpEyBWAAoYALEDEMsAxYNcXN2eMCAAMxDbgBiswc4MQDW7GEBq
                DA1BYhIg/UCsAcQqQMwD1TMHqg8dMELFlwMxEwPEDVxA/B8IYPIgvBmIWaDyLGjyvEAcnJGYkl8enJhbAGU6lyalFjP4l5aEpFYw+GYm
                F+UX56eVKGgEaSp4+AT7KIBUpRYpOOfnFmTmABmGBnqGDKtXewa7+3FA3Qai/dH4wR6uEVeAdADQJaZAOouDgTGKA+iFBAGwmogAoPMK
                IOzQUKC/JYD8B4JwfjzQm0ZAn2YAaZDbZwO9w4jkT3cGhglNTAwNzqGiDEIMEHOYHJBDrMEeRLJB7YDZywhRY28GdOYjrPogepcAtX6C
                useNlYnBjQ+i1g5oRHCIY8gUaPgyIsUPenwRAowkqifGPADINXdYuAIAAA==
                """,
            // Dynamic instancing and SH / nonInstVs (vs_5_0)
            "373622618E52986939D98D039C77236502129021DFC2FB55C587809247A3F129" =>
                """
                H4sIAAAAAAAC/8VUQWsTQRR+s2maUKQJFKGIwgoe4kWM5FCKaGM2MYEku+yuMZ7itt22W9JsGbfYggctXoqgHnroLxAkCIIePXrwJ3j2
                J/TQo/XN7kw6G3bFm5O8fTvvfe97376dROs/qK1+eXO/dbb8a+HztW/vrn8sEQAozgJk0VfQAgXgO9rVDN5j0NTqjSXc4xdOIPJ30SD7
                +xxeARQUhimXWWwRTUUrod1AuwTRegHJi3A7+kuO2aORFxwYLtWo83yyqTk7LnVCbpQKP9DeS/VHvPYnXlak+Arhnj/LU74/xyX717xO
                1KbhTjD+ks2Q476m4PaY7IG+uu2uBbb/2KfDddgY+k5Q2a/AeDzO4FPM4Cdt2URwhLW2H1HxmOmO1l3qjTbbzoFLYc8bBchKYAFnkM75
                ifAh/MM8oj4dJ6Defs+AjrdG/Wf+RqCWzJtqs221VWvLQQ1qzd/Z9YZ4U759qwzjlvWw2+TcebQlqX+G+0IOoDoVZzJyGDd0q2W39C50
                dbNTbYOOfEYCH5H50LQkPiyweoMJpV3v13Td1Nj8rWa9byCpgchjxG7ngTwBmGm8VUMONkWxJ3w/QGpajN68uGe5TUyfqsWJLpfl1Ci3
                hdKVSHf+lJ+a3uXIi14MdwdgTuRFnK1Z3q8xH/kkHOP/cCWOA6mfiAl8RtLDeveyF3kypYdI8VCPxJmGC/XMJeDUeB+m46wQxzFdVJpT
                yHsYn5PIi7iYU4hVLuY0jRNzknF4zR0KnBL3eKayIrfMPerLiXc70c7x91CiZVftY34m+U8tPDvzU/91/2P9AUVQfWIQBgAA
                """,
            // Dynamic instancing and SH / nonInstPs (ps_5_0)
            "5832BA01F38892D2A1673787846351C0616CE06EB59BC5D48D51F9F4A7E6424A" =>
                """
                H4sIAAAAAAAC/61Uz2sTURD+3m5iQv21FkQFD4t4qCDSlFIUpLbJZk2gNiG7agShppq2kWjCM0UED7V47kG8KN5FcvHif6AH77l79yh4
                0Ev8Xt9bdw1qIzjkY2bffDNvZt4Qr54vDN44z95/O/bx+nf73eaFuQ8CwMk0wB9miccWMCCyNrCVAmpe0V/gt+K1ofVFAunhEE+Ao5bi
                5HLq7DjhElPEaeIAtNzE70UYXL3f6j2qNqUnGw9n0O8rfoZ4SnQT/FdCa4fgtXhrvoeUpB4IzdmL90noevfifeb5tOHhL7yvPF8Yg6cu
                q47B20/erTHq21TzWwlKixJr7U6jN8sZCticbQp/ktciEbcem6s/zbyMzZiQjwkFXGndlp0HnbWeO1U745aWgiU32GjcaUq30LnXbbVp
                5KbP5VhOvxxcXq6aPrLE+cQO2MY+THiJGm3jz3AZgmsr1UpQDsuVZYTFeqFSqXkqb4V5zxpe1uxfMj7Ky/iwIdebPQYFpWK9K/QbqF27
                m4W4AaT8HR2tdm/VgS0dZzdvk6m+uPq1NtiCpd8kM2le0J/UvEizh3TkmzCa/WaksfeNxM2Rv23OhFogbF06wnZUjt28O3FX/iHNU/5T
                I34x4s+P+K2EfwY4GNXjb7umLnL0/fMx6Ld0Hg53Qpo5qDMY/ssXJ+YjIOrH/bUfOkQQLobP1V6bWpDYh+R/wr+Ihf8jPwA2upWOHAUA
                AA==
                """,
            // Dynamic instancing and SH / instVs (vs_5_0)
            "6B89B6B4D3CFCFB09ACD30C4B367F954EE65B2DDD026C31AA1E2993C541F71AC" =>
                """
                H4sIAAAAAAAC/5VUTWgTQRR+u5smsZYYooL0IIuIVBBpShARKU3zYwJJE7IxpqDEtdm2W7a7ZbO1LXioFQWhiAfx1IOnethLD/buoRdP
                iqfitVdB6MGTWN/szKxbm5Q67cvMvPe97/3MzGab45nHyvLM6JMf30bffk7m9t6XBQB4FwXowzmFci4EsI7yCyWE+lo2l9+VAPAfdoHO
                t1Gg7/cBPAXYkggmmSS6CygyyhDKZZQBoGMDug+ByfYxNiI7XexiwH7X1J2VotlxVHNKN2daVc3O2urSMDXgLqPOa7ZKt8SSUQ2jaE5b
                4LobjEMWqPCxzfRNDDQWiLvDevAB9fGAvsB8CQfJLSXS/QGO4LxIcmiNL+qGo5ud4bRtqyvAE84Z2jxDVB7NaVNO3bpn2UaboqYNS3VS
                yymML0EI/3qNZwKP43nXLUpGWaihppltzcZmldQVzWYW3XRS2BJXgLNYe2/+PeSfQ1lnNW+xNenTJ5y/o6wCvVMC3gQR842LR3keEBzT
                j7EzfX1s38qqY+vLjSq4J+nBNYmuQ4y7IHXnNiSK4Wy9cKuoxyfhCRnr0rFnrHY0dim1YhbaS5bdBhe83go9805L3J/7ZqxF04HWgtr2
                TmgE2PmIPTmeI0dZn7KtjjXtyEO1q3KhpJRkZVbFM5cz1vyCbuAiOXw9CUXlzsQCu9OkrmqAh5UHZyIAk//oSQUR1D9kuijTee8SF9WK
                UqwXKxMwUamV0yVQGq1AM1y3gnFnu8QVgnFR7neLG6V6IeDjxY0BieOHrueamUqlRsK5SiHXJARVRH9E7FwUhMkohPKvZI8jAV6N3l5g
                d4Hv+bemhSnYcfrq+ZrosQehBK5FVssM7vfluJ+bRrBy3F8nZIrF+kVS00V0S7CvST/j6V+V/RO+Qmi/AFziGDYL+GhO4XwDnxrn5Lab
                uNwHGrNxnuqwljDPaZDhRgBOcxzavSfAbWFWaz5G7YgdCGDD/DvM8ZuDh/EQyIHruJ8U8MNcowRHuBp9Ps7/vo8wHjGg9/ILcIs9cGS9
                2d8FJ/s98e/czzOHcaSHX1mOpIfEFn7ZvYcch/YjPfT8Yj52wGa2/Fr3HhL8C4nu8TeyxvHi4TmL585tt/72MsLvGqkniB/FtJV6uv6G
                3XfJ7yNAjOUBgXd10vG/+F7jD6gTr9egCAAA
                """,
            // Dynamic instancing and SH / instPs (ps_5_0)
            "9EED5270C689E22C15D10E32480464CC839E11CE6533D2D68313C8F937FBB321" =>
                """
                H4sIAAAAAAAC/61UQWsTURCe3aRJDFpjVawgshSRCkWaUKWHUk02iQ20TexGbaGQbpttu5JuymZDqfRQ+wPEg4J68iIIufTm1YvgwYNH
                j1I8CB4U/0D9nm+23cZEPPhg2G/efDPz5s28zc5mdD29N/Xl1fd7q2++3b52bq9fIaL3EaIefEcgz0JEsTDRGGQI+zPZXH4eeypsr0l+
                xyDUs79PD+ETEpxkUuz1QzTIIOQS5DjJtUWdl8LytINNDdjvOLa3WXAanuks2c5KpWS5WdfcSEmDgLpZqxWc5Tq1ttjnE+RzIJ7IgaPS
                KAIn2g/BXJHzjCr1fazgtylSVTJNu+bZTiOVdl1zk/yD5GrWGjOMibQrjcu1uumNUKvVUpBZoTB1WymFDr1XpPeBvnhUz7htehs/08bX
                pdoaQI4xrnWBsbiHdcaib9uMh4EfM74J/JJxCXiX8QLJmVHoAu4tSm+VP+s6i71dvs8w3++HLvf7Q5Uc/5a68cJiPkmKWInQX/tlNiwe
                HKuQpepG3a1Si+g0zq107cc71ff3ffV60/Gosm5WqWk7XorQUxFD7RrjGM41ZS+59UZ92dMGZ65oE5PGpGasmlXL1fT62rpdA0gOX01S
                wbg1vcrzKeoqBUaTy6OTkPlA/BDbo1G5rwR8fr8dAONupVQ0CuVCcZrKuVm9WJzJinksIt8Qc2P8ZoNx/XzwL5vuiuXByZjIzX7lGXgA
                uR8jZS5G4fwj6d0LmSOp+293MUEhN5GQOEahPmBhs5DmpyZfIepWRU5o0T5+mfk+6eN/sxg13xbn7yj4LuNIm99FlCX4Asc5Z3xbO+jW
                ZVH2R6IDDn8VDDuuk64j3w7HFHt4GTdOoaWCL2KgxjAF/PK9kgtOfOCQE/H70YmXaeOpHXgptMGvMb8jeZEAT5VnGz8U8FQZF02Nu3zH
                Yo+Y/+L5+XFfyK9VO1orDIpRTpefQDsRmAl/PtWjv85/Xir9n/ULcLuor8gGAAA=
                """,
            // DynamicIndexedNonPromotedLightIndices (vs_5_0)
            "68DB530DC55B5C4A97EE82CF9300584425620A26B5254FB106AF262D6B887F3A" =>
                """
                H4sIAAAAAAAC/5VVz28SQRR+O5SCxFA0aWKMMXvwUBPTFEPUNMaA/BAisIRFxBNd+VFogDXLGmvSRMqp8WA8GNO/oBc8+BcYj15N/AP0
                5sEmpjEerW92ZrYDArGzPN7s97793ps3s5Co3I2vrv3ofmhFvi2/OLz89vDzfQUArvgAvOgjaCEPwAbad7S9RYBiIpn6QgDwA/vA/G00
                8P45hl2Ad4RywmGKXUBT0VaoJtpZYGMH/h2KZC+nxIkUf9Br288LDStlGd2Ge5ewjGcw2uGcT2hR6XmqSdd0DYNfJfwn91Gew6+w+2Mc
                sn9Ks1Rzhm21t8sFaHZMw45sR8CD1wJeswZ9+Jfyfzn8hHFE3bN4l5D3mu4N14uS6bw64u85D+bwbMQ/8r2iY4/M64H2eKtRs0vmQ9Pq
                1DnmzEsmC41hltHrN02rWzBws/q8bzAaKdg3ZU7fbhKRL9vebNkJwzbk+0yv3q41+uDqkDk6uXbNMvtm01ZXilfVdFbPqnrLqDcsNW52
                n7Q7OAmvrYYho9/Lp8Ueod2SdDzcL+G7EZvA6Tb5EC9oeqaU0fKQ14q5WBY01BtgbIHrtaSz7urR/k/T8zNcmcD9PoYTCXfejSCAXq66
                JZSSlbimFRPY6pGeTlb2kVRAhQPkbvlBeYRlpV6pjiatT9xTrQBaFaWtEDs5Yk65m8g7UkPuOho0pobc+VCan8c5YesmhPXTf8RPY3mZ
                eZGTPnMdU4u4wOlY5HWkgsxP41E7uDjOAymfwATfI9VDc5e9J3Floh5Fwp16JM1ZPKeewBSeOp6H1vF7aZxH67KkPjm6w/E+ibjARZ8c
                Ljnp0yRP9Enm4bdvKHhk3CfwZ1PE1rnH+nxiz93aOf8GliHOwPqA5TzDcXEeAqHQYJev5Q46vRQrvcH5Oelc418NBCf+H04zTsufNf4C
                5fG29CQHAAA=
                """,
            // DynamicIndexedNonPromotedLightIndices (ps_5_0)
            "A623AD87CA6683442E82CEE246462C83BA0F67FA6FAF7DEEA27E47F956C20D4C" =>
                """
                H4sIAAAAAAAC/51Uz2sTQRR+u9smaSq65lAkeBiih4qlGBv8hSQ12cQGYhOy25pgoW6TTZM2ycpmRb1FEREEqehBPYq3Xgr+AXoUBOlN
                vPkHeNKrEN/szIZNTFv1hceb+d73vnlvmI1SSqZufH7+6dnpbPLEzsVHkdmlLwIAnPQBjGOMob8UAYgEoKE/RrCopDMriFFeE1i8jA7j
                vR7cxxqRcqJRih1DJ+jTVBP9EDBbgT9N5FrUl9oN+17BsBRLvwPb29uUT/t5iP7NU5MTWJzn+ybf99C8cUtgnIN4bxHfwijzfj7uwfuO
                +M5f8H4h/oHfAeXJ4mjebTrvan5tw6jYmnndtJpVqDVN3Y7djdH5JZBgDH972U3B1XBqNZNJDWCW3u7UTKtV0C291eHyKC6gtrCP9vu+
                dq6xXrcV3da9+2y72qgYHejriPvoXGtULLNj1mwyXTxFFnJqjqh1vWpYJGW2bjWauIiemY1CVr262MUa2lUAvc416DVLfH0E3fboSzzv
                9zNcGMIDnC96cOfNYVJdXi3k1ayWzS+Cli6l8vmiQu89j33MeOrJ0HluH1iv6da6YWORupAuzaBwAfEn6BsBEMoBGMs8Jc55h9HXZJAs
                WXZ06TqEa5ozUPYHkR1dnFkU2Bvzh4BhmRCrcaOCn4WbC/J4AfkWX/uG6mQCwb6WyKKIH8Xm1Nf45lQ5sbv7Jk6xswATw7qC8/HMJ1js
                xqN4JRGeu9Rls030eQDncevmwx6Nubl3cRpfvyonaK8hMnhO2DNHvwd+P6z+Z+L4iLk1L99znvMOPHPz/hLBLvGJ/D/J5dO5I2TU3N24
                G88R8LlaYT73JK9NHlSLfT8gA7kEXrigale0F7g7OvRuJz3vXoB/M/E/64btN3AN0sQkBgAA
                """,
            // PromotesLightProbeShAndOcclusion (vs_5_0)
            "C335A71338043AAAE5DC7C9A67E2D7964F3B31EF6FBC04EB8102EF911ACCBEB4" =>
                """
                H4sIAAAAAAAC/5VWz0sbQRR+u5s0MYhGW6GIh0U8WCjFlNBK6Q/zwzRC4i7ZNI0nXeNGY6Mrm0gteLBeCh5KKVJ6aK9FyKXSe88e2r+g
                UPoniJQeSql9k53JTrYbjRNe3uz3fTPvzZu3IcliPFE+mFz95jvcGtgfKd/+edgjAMC7HgA/+ijagg/gI1qQAIjnktOpMXwW8fEt2P4u
                Gvj/nsJzgN8S0UQiBLuKJqONo42h9YI9tuH/IXC258GLHP9ovVJ/phpWytLXjNZT0tKfQmObao7Qprj1ezT+dSQ3BAc/pn6KxghS7hQH
                7zdJlPmsXrcqWwUVylVTr0e3oiDhx4efToMs7pW6iyFLtobl3UkXRd0r9GGqK0reum3Ef1CdeIbuhWTX4Tzda8ku7nm694iHu9AdIC53
                ofuE+EQXus+kfl3ojhBXhfPr9x3xhS50dm8oi6tGqZ43H5tWdYlizXnetKk2zNLXa2XTWlN1bOIa7SdoNATsJ+GMflIkFk9LxyxnuuxM
                F1vTuCOIO4K4I0jQmWqZi0ZNKZWqm7WKuc5OxJ6zeu2JZlTxDKYF2UrJMmtmuS6P567J6YyWkbUVfcmw5IS5tlGp4iQycSOCZ5nRHs6m
                Wc+jTXLnoKWE/gBAzIWTtg8griraTH5GmYVZJZeNZUDB/VSP/QR+P7Sk1364QCvMt7bMTxcTipJLYpoNLT1dPCY9gco/qF0NgjAH4Eu9
                lJtryW2wZxJ7CG0et7bCdmewOdEuo+5EDrfyMggn29wKpu6z8w6e0K4qDNme7U10NwFCjGc4GZdovFSf7b10xD4Mt+uAi8cwppe4fEjs
                gt/hBVc+Aoc38+H27KRr5hPy0MntcUgev/rbdSQvi6tTc9/d9joxnuGsTk2t6NTJrWN14nX4HdhlOrHdY0/5GXeHeswvwPZt5U71tzi9
                0PxB33kwgOcZ5OpDcujj7oTwoy6+38XHXXyY40k+pP4Ef8PyDzlrSWyJWztA14pcbJ4fdPFxF3+Z44HWgtWTedpfgVFai2GXJ3czSOch
                l0fNDvtt8LrDK3wP0pj4hyPE3jd2FyLW/+uXzD1mBLuP16LlY/l9nI/QdxyoH3b9L7nIuKi+0/gH2C01uZwJAAA=
                """,
            // PromotesLightProbeShAndOcclusion (ps_5_0)
            "3D95D6DC93B073E8A6DC06F6BA2258DCD4E9453DC61FE2FC5437022C012A1FDB" =>
                """
                H4sIAAAAAAAC/5WUz2sTQRTH32ZTE0XoWvAHepmDQgUpWQlSqLRpfplA212yq0Yo1E2yaVM3mTK7wQoeaqlX8eDdqxD/gB68iAevnvSa
                oxdBvEt8k53trpS020m+zJvh877JG95MsZ4vqAt94+/rG8MvLz+//3r467sEAN+mAPALWdRPGSCXBPBQWdysFUvlj7jHOQf8+T4KpkYj
                eAWwL3NGVfneNRRBzaJuoi6CP9bh+EgIL66HvY73QrdZkVnPYTAYrIvcA9SOFOa0Ev6cE+sDsR7hiM4fEj5zGvcJ99/irAhuOIFLYo3D
                GNw0cr9jcNdlv/DTuFvIKTG4DHIkBreAXCYGV+Y9EIPTkdMFlziBayP3NAbX532woTW27aZn0seUOS1oO9TysrtZ3hcyyJDEz6Sxmwg8
                xrkm9a3+22NWz21T1tUtZnVdYY/mEnpLJ3j/OPI2KsssDDfDsHEU5kMgHwL5ECiISGe0Ybtas+n03Q7tBScQrFct95lhO1gDZbDaaTLq
                0rZHZmu3SWXFWCHGltWyGSnQ7k7HwUDNzKlYS9V4sKaLs06j5kUN/CrJIp5GFSP1iZaEVArAeLSha0bVrGprYJbqBU2rFfn5a+h7R3Bp
                cdej+YEv5psW27Q9TDIqpfoh7xXUHGo7DdITvFLlN2T8/66iGgrITFHGvjZa/SF+521hCXzvEoHzM6Ibg7zLkfgK6i6EzAUxS+MHILfk
                z3uL8wRSTHifC/xm/N+9hy/aPonm7S0tYmiYy+Y78N9HKfJ2yZHaJTjbOCs/afwDBl1z4dAFAAA=
                """,
            // Vertex color HDRP (vs_5_0)
            "57EC05552903CF73AB6AC0B3AEE6438AB32C6202E5F6874629A6A887AE5E2D14" =>
                """
                H4sIAAAAAAAC/5VVz08TQRR+s0tZaBppSIjgaQ+GwMVYIAR/tdS2QGNha7cW9NIssJWSwpJtCZhwwN5IjOFgiAcPJiZ62IsJN88eNfon
                GIOJZ2LUgxHfdGbKtGmJTPv6Zt779r1v3rydxhdux26Mv3pweMdK3P32Jnrt1vAnAgA7GoAP9RhKSgH4gTKjAnzpBMjEE1NBXOMXXgLT
                N1HA9/cEHgN8JxQTClFbP4qOMoRyGSUAbOxA60G47J3ho3JvvVh5lLbduGttgbliLdtuznKL1mLJLk+XnEWrBN4Ox35GmZTi7AnO6ExL
                9t9cT3J/P2HrExyy3qS588biqr1UyTrzjltahkLJsSpj22PgeZ4KKnTgp90IYNwn5P9yvSAME+S4921w+VzR3kq7zuqsVXGL25Cv0TI3
                rCU7Zq3ZrpV2yvnkesV217E0jC3lSpArOYPrO8w3W1xynbJTqOhDmWF9JmWmdFZxPeasbRRLOAldvRKCpDk9R/uB9k0Xyq4UR+W6R2s8
                W5WfkYb2/Sa7wvEHTXZVsiuSne5CpWdqmMls0piDOSMzG01BzEgZGcgmFmKGkYmDZyDPFH+W8pyQ+qvOEyXegie1m7l8PQWL7XnmTGJh
                X6X9ROAIMatdQO4jpamneu15yk2sCa9RHsO6wWDNL+ZEmivSXOXzXpzTWA8x1rEerPO20UfXdL6CW1PYvrqOgWFyfUwLPhQ3AuAXfmGn
                o5NzmrrAdCscjf/6UiMOpHzCJvC8rt2u8CtcV/XdKOfTIXGm65zvNAZp4kwke42zlLcdrsbZ3wKnN+ahXH/2NOIoL1eqJWHcG2pZ31u1
                sZZE2m8rnKiljMNfrdpcK66xL33Cd51r5KeJuHXuIpYO/t6mWApeKr82n4fLf+Yjx2+Pwpxbt8D5uSaIKxQGI1SPjh6GJzh/ynVwgPWl
                wi7XCL7xYSYsVpXj/LxnCcf5uX1Eh8BXnqdzgPU7jwUfPwQiQnKnZ6C5vMfFeR9oTI/TmnAfy7MbQSLEzEazz3B1Ubor8OqAvqb/lfOM
                8+LbjX//dbOQfAcAAA==
                """,
            // Vertex color Unity (vs_5_0)
            "C5073C2B99579BD3F7CC8692AFF55045534D7B7AA83782DC5F193CE70CE41A3D" =>
                """
                H4sIAAAAAAAC/5VUz2sTQRR+s9v8MAQbiorxtAUpFURMG6SIJKn5YQNJNmRjGkEIsUlsampkm2CEHmpuRRAPpfToyctehP4TFSp4VzyI
                3iUHvYj1TWYmmQ2JkAkvb+Z737737ZvZiRXvRn8cV+IF/9f5D9fnNcerkzYBgC9OAAf6INonBDoKwClaBPFcLJ44QAyXcATM30EDx98z
                eAnwhFBOIECxy2ga2iLaVTQvsLEL4wfhtv+fGLX7T+utF9mqGTPLzweLhFneroK1yzknaBHp+X2OB4kd/8l9hL+Lj7D1GQ7Zt2mZkv5o
                q7rRyjfXm2ajArVGs9wKdoJgWZYKKszgb9KYwbwPyTS10uWWWe8UspCub5jNnWatpS3mrmlrKSOlGZvlStXUos3tZ/UGTgI3bwTAShr3
                Mm+B7Z0bbU+qr3I/67L3V+V9cSH+ZgRXOP9wBFclXJFw+vYqJsvqRjKf1DOQ0XPp1RRE9ZSeg3y8GNX1XAwsHXWm+LNU54q0xwOdaLEx
                OiluFEqDEiy3ZRlr8WIDSVlkfUbOlhvIA5SUeK2x/qOJNeHrEqY1fb5+XMyJNFekucrnczinzz7GFD3NN9BdxRhd0/kmvprC3svdA8Yp
                XGRe6KG8JQCPiAucDifXlDjP/Dgezf/uip0HUj2BCb4q6aG1C45hnIzoIRLe1yPlnMTr6/GM4Wn2OlTHr1k7j+oypT7183btfRJxgYs+
                9bnKsE+jPNEnmYf/rq7gKXaPZ84hYre5R30ukXegXeTSwDM3kkvBD/x3+yi082c93Hv/PcS1nRM8D/cEebXaQpj65eXj0ArXT7Uu+NmZ
                U9hlFcavOcSM5epynoefR8J5Ho4vaeD9xus4/ews81zw8dQbFlYY7oHL5OdX7Pehi/lbtCc8xurshVEIMfKr+QNcXZLuAbwW4MLIvT3N
                mJY/afwDWtHXx9wGAAA=
                """,
            // Depth HDRP (vs_5_0)
            "11BA9A620C06F49D041B118B9F10AFA0D957BB41FEAE7E166B713A2DC87BA50C" =>
                """
                H4sIAAAAAAAC/5VUv2/TQBR+lx+Qlop6QaqYPDCUBZEqQkVCqMZO2khpbcXBhMlyUrdx5MTVxdAidQC2SogBdWToxOKBGWYmlIE/gYGB
                uQPqRHnnO4MTORV98ad3996n7325c6K1H6nff3x6pyofB/ePv5JVZfycAECvCIAPVBCNHMAJ4gwxLgA0tWpNwjU+cAI8P0BA8fc5vAL4
                SRinXGa1JYSMWEbcQiwAj0PIDiJwdEGP4fHQC18YLtWosw9mz9l2qeVQz+n47mjdDzqOD9Gh4H5DrKV0jhLP2DRS9TOR10R/ifD9OUY6
                P2Ozbb3Td7thK3gSUH8bdvzACSsHFYiiKA95KOBnViyg7hvyf7PeE86RBO/LDJ5tee6+QYP+phNS7wDs2Ja553Rd1Rm41DGCkV0fhi4d
                4tFwt8wrQa/kAq+fcd6m16XBKNgJ5eXmbXmjYTZkfuKyGgz2PB8X5bt3ylA317cawmcJsZrSyYu8eBVAmaqzr5THhaGb9VZd34JWta3q
                elNDgzpqGhmaJK2J0LI08WUzLTtLNjI3qu1xfP8ERsjtl4A8BSjU3sqxBjuRZM+02G/BRkkqSXGfrVdwzXq7yDuVpb++XNaTea+H1nPc
                d+kUOMe6wXMyi/FWAOaTflJncUXMq13nOYvH9D/cnORBal5SS/ji3OZo0s+J/Fp+qQg/hZRntreK/zTIlGeSqseeU3Nn8WLP8xk8eXIO
                8/prcZJ3D68jOd+auIOHaMlsKa1jXF8T+sk9zk39h1wmLsufFX8A4U/MLGgFAAA=
                """,
            // Depth Unity (vs_5_0)
            "3FD08D16BE9057792D2F6C4C0B18B52C075F9E29FD9E7F112F8BE2BCB95087FD" =>
                """
                H4sIAAAAAAAC/5VTwWoTURS9r5PYkIrNplBcvUUWFYqYErSLUlozGRtIO0NmjBGEMLbTNmnqyDjSFrJQcNONG7vwC0SZX3DjQujCheCP
                lC5cWs/Le1MnYSLkhsO9796Tc8+8YfTWw8qvr98vit3lmXfFB2++ffjxhRHReYYoi1wGfqJRnCLqA4voN/SqcYYejvSRZF4BKPvnit4S
                HTDBKZVEbx7gwAJQBG6SjD6lB1M4/c9M4PGLTnhieYEeuEfXByNwDz2K+opzDqwl/n+q+mU23L9QeU09S4HJ8xUimV+LNW3zedfbDh3/
                iR/0dmi357th+bhMURRppFEGv3GRge4zNsmuTTcMOsdNizY724H/yt8N+ULjDt+o23Vu77s7XsAr/uHLTg9F6d7dEkU1+9FWXWnngOXE
                fk3l2Wmi9ZG+sKGhsEy75tTMLXKqrYppNnQ8mAlNK0WTJTUBPU0TL9xuttNkI3uj2voMkgVmF9xujthTXJPxnsv7AuIzU+c2JINCYTAX
                9RJqMdvD+JIXrn15YsblbB/Wp6Tv3CVJTnNO5niX4C0R5eN53BdxQ+0zbsmcxhP6n24P8yixL+7FfC3hR+xuZv/N2YgflugP/CQ0x/EG
                fvIpPD68R/j4PTvMu48vOb47Q93vKizZzrpzhjqv9ON3lBv5RieJSfnj4i9N2fFcyAQAAA==
                """,
            // BuildVertexColorPsStage (ps_5_0)
            "87F49B3A09BF1FF1DD7F0FD0ACB2BC11A6EE0AB57174F46E0601EDF910498490" =>
                """
                H4sIAAAAAAAC/3OJcHI+Kt2SueSl2cTfvCtfBexgzWRkYGDgYGJgYAXSJkC8AIi/ALEGUCIHiINcXN1SGFCBDYhg/f+foRHCDnIxNATR
                EkCsANILxCpAzANV75uZXJRfnJ9WoqARpKng4RPsoxCckZiSWqTgnJ9bkJkDZBga6BkyeAa7+/kA1TOB3ATEFlD9IDcyQ9n8QOyC5BZm
                qDw/UCI4LD7AP9gzxNPfj8HZ38c/iGH1an+gmTpQNRxQ9yHrhZkJ1BuSWJSeWgLUE+zhGgHyTwBULouDgTFJgIH5k4AA2JxUoNZPCgJg
                vWbAkICx3eQg8nZA64JDHEOmQP0CA0xo4cjIQBogVT0uAAAfU1vfCAIAAA==
                """,
            // DepthOnlyPs clipped (ps_5_0)
            "4BB60B7355177E504E6AF7D734BDAC2AB3C08AF4F423B2E3E720ED1210898424" =>
                """
                H4sIAAAAAAAC/3OJcHKeH7LYIDLymuK1l45Br90t9jIyMDDkMDEwsAJpEyBeAMQ/gJgDKHEBiINcXN1SGFCBDYhg/f+foRHCDnIxNATR
                EkCsAMQaQKwCxDxQ9b6ZyUX5xflpJQoaQZoKHj7BPgrBGYkpqUUKzvm5BZk5QIahgZ4hg2ewu18AUD0TyH4gtoDqB7mRGcrmB2IXJLcw
                w+SBjOCw+AD/YM8QT38/hhDXCGd//yAXhtWrV/sDzeWAqgfRwR6uEQeANMguAyDO4mBgTBJgYDYSEACblQF0AiPEfi4jBgGwPjeoHJMD
                iNfgAMEQIAUMDbg6KA0E7EJQthSU5sIiBxNjBJqWlpa23xCHHAjwMrAww8TsgMLBIY4hU0CGQcMAFlasSOHDyEAeIFcfDAAAg3TFbmwC
                AAA=
                """,
            // DepthOnlyPs opaque (ps_5_0)
            "5F3D66D749FEDB8885374EE5147582D3862BEAF4B00CF69C607F3EB866ED63B4" =>
                """
                H4sIAAAAAAAC/3OJcHKu6Hjgs/XZ33ev2LykUue9m8DIwMCwB0iwAmkTIF4AxD+AmAMopgDEQS6ubikMqMAGRLD+/8/QCGEHuRgagmgJ
                IFYAYg0gVgFiHqh638zkovzi/LQSBY0gTQUPn2AfheCMxJTUIgXn/NyCzBwgw9BAz5DBM9jdLwConglkPxBbQPWD3MgMZfMDsQuSW5iR
                5IPD4gP8gz1DPP39GEJcI5z9/YNcGFavXu0PNJcDqh5EB3u4RggAaZBdLECcxcHAaAc0JjjEMWQK1DxcAJ8cLQEAnE1c0bwBAAA=
                """,
            // HdrpGBufferPs clipped (ps_5_0)
            "424900E1C741D9DCADC9CE5371557CB7F5EDAF5A9660DE518BFDA238644B3175" =>
                """
                H4sIAAAAAAAC/3OJcHIO+jrJ6WTeDolJ89jmGh39d5iRgYGhg5mBgRVImwDxAiD+AcQlQIk3TAwMQS6ubikMqMAGRLD+/8/QCGEHuRga
                gmgJIFYAYg0gVgFiHqh638zkovzi/LQSBY0gTQUPn2AfheCMxJTUIgXn/NyCzBwgw9BAz5DBM9jdLwCoHmgtAwcQW0D1g9zIDGXzA7EL
                kluYYfJARnBYfIB/sGeIp78fQ4hrhLO/f5ALw+rVq/2B5pYA1bBAzc1A0w8zNwNqFrK5MHEmJHEmJHFmJHFmqDjQHSGJRempJUDLgz1c
                IwqABoH8FQPEWRwMjEkCDMxGAgJg81OB2j4pCIDNgLGRxZmQ2MwQO5kYIWHDZcQA0ecGNYvJAcRrcIBgCJACxhRcHZQGAnYhKFsKSnNh
                kYOJMQJNS0tL22+IQw4EeBlYmGFiZsBghvkJ5KazZ3zsRNa52wPdZQfE9jB5hJshoLODw/7sGR64PBOaPAzA5JkR8q4gc4EYnDSAljAG
                hziGTAGyuZHilBWKGZDSFSmAhUx96AAApIkH3IgDAAA=
                """,
            // HdrpGBufferPs opaque (ps_5_0)
            "CC35238C8519C11850007DBE834FAADC894C2FB7BCEF1EF210768C954A8C7846" =>
                """
                H4sIAAAAAAAC/3OJcHK+3XOCaaryj8lmthZtHsdFXRgZGBheMDEwsAJpEyBeAMRfgLgAKOEDFA9ycXVLYUAFNiCC9f9/hkYIO8jF0BBE
                SwCxAhBrALEKEPNA1ftmJhflF+enlShoBGkqePgE+ygEZySmpBYpOOfnFmTmABmGBnqGDJ7B7n4+QPVAaxk4gNgCqh/kRmYomx+IXZDc
                wgyV52dnYAgOiw/wD/YM8fT3Y3D29/EPYli92h9oZglQngVqZgaaXpiZGVBzUMyEijMhiTMhiTMjiTNDxYFuCEksSk8tAdod7OEacQUo
                FgDEpkCcxcHAmCTAwFwkIAA2PxWo7ZOCANgMGBtZnAmJDTLfDBjqRVD1bkIQtSCxJqgYowOIbLAHinHAzGJyQPi3s4PD/uwZHrg8E5o8
                DMDkmRHyriBzgRgc9HZAq4JDHEOmANlsSPpY0cxhZCANsDJQBwAAEIu7yegCAAA=
                """,
            // PrepareHdrpMeshDecalMaterial (ps_5_0)
            "DA0DF5306896B58CE81D8A6E370D597EBFC74E34DEC67F34565895FDD430B8B6" =>
                """
                H4sIAAAAAAAC/3OJcHL++TOX/0GOXe29rWt3JJ/w2sPIwMBwg4mBgRVImwDxAiD+AcQlQAkboHiQi6tbCgMqsAERrP//MzRC2EEuhoYg
                WgKIFYBYA4hVgJgHqt43M7kovzg/rURBI0hTwcMn2EchOCMxJbVIwTk/tyAzB8gwNNAzZPAMdvcLAKoHWsvAAcQWUP0gNzJD2fxA7ILk
                FmYk+eCw+AD/YM8QT38/hhDXCGd//yAXhtWrV/sDzS0ByrNAzc1A0w8zNwNqFrK5MHEmJHEmJHFmJHFmqDjQHSGJRempJUDLgz1cIw4A
                xUD+MgDiLA4GxlSg0k8KAmB9MDYjEpsJiQ0y0wzobJh6JgcGhlkzI+1nzZS0A2EGhgZ7mDwjVB4I7BEYIc+EkEcCCHlmuHyDPTIGWsIY
                HOIYMoUBkk5ggAXNJEYG0gALA3UAACU8fcLYAgAA
                """,
            // PrepareHdrpDecalProjectorMaterial (ps_5_0)
            "5DE029A9AAA85302986C255413B7FB8FAD2775E2B101678DB098F562C7AD926F" =>
                """
                H4sIAAAAAAAC/3OJcHJ+VM8nulbe6+HPz5+OKvOlOzEyMDDcYGJgYAXSJkC8AIh/AHEJUMIGKB7k4uqWwoAKbEAE6///DI0QdpCLoSGI
                lgBiBSDWAGIVIOaBqvfNTC7KL85PK1HQCNJU8PAJ9lEIzkhMSS1ScM7PLcjMATIMDfQMGTyD3f0CgOqB1jJwALEFVD/IjcxQNj8QuyC5
                hRlJPjgsPsA/2DPE09+PIcQ1wtnfP8iFYfXq1f5Ac0uA8ixQczPQ9MPMzYCahWwuTJwJSZwJSZwZSZwZKg50R0hiUXpqCdDyYA/XiANA
                MZC/DIA4i4OBMRWo9JOCAFgfjM2IxGZCYoPMNAM6G6aeyYGB4ewZHzsQTktLs2dgaLCHyTNC5YHAHoER8kwIeSSAkGeGyzfYI2M7YFAE
                hziGTGGApBMYYEEziZGBNMDCQB0AAO4wxh/YAgAA
                """,
            // PrepareBuiltinInstancedMaterial / nonInstVs (vs_5_0)
            "38BB7CC7AD57F24ECEDF25B2156E76E9528AE17EF4681DA6FD0F9DCEA8ACED9D" =>
                """
                H4sIAAAAAAAC/5VUz2sTURCel9+GYEJQCIKwiIcKRY0JUlSSttnEBpJs2F1jC0KMbWpTUjesESsUiT0IvfSk2PoH6CFHPXjy7MGCB896
                kt489CCerDO778XNkqh94cvsm++bmS/7NivPz+a+vE3IF75H9k8/3v767cXVFAOATgDAjzGNiHgAeojPBEyqcr7wCUW4hR2w4zUE+H8d
                whOA14w0ySTlEggJMYE4S73AXhswejGOrb9whBv3Wt1H1aYpm42Hg03BbKw1ob/BPX1A9Bz1W7y2g1/TjnyC2XGa103x/SEuZ7zF6/6l
                e0B26sqd1eZiVzduGmZ7CZbbRqObXk9Dv9/3ghd8+Bm3JpnoYdXqht0Kdv7Tp11bbnTN1nqtCuXWomncN5a70oR6TporaSVJW2ksNU0p
                Z6x1Wm28SF48n4R+UbteaWO9FxFCVB2evDxGgwALrjzZCGL+tivv4bGqaEW9qFSgoqjlmRLo+fmcoqgy3QsFZ5a4lmZOOc56MBMhj5hJ
                ea1WH7TPKSVFxabaXH7+p4f8M3iPmtUQMPTsK2xLVj1aBbGnPnQSdWxrxmIWL66Ju4v0gRQbeGoiR3u6XkHbHttz6ABsTe2kHcUs0l0C
                CAte5GkF+LzCcTuO0lH/V6eGdeCYJ3JC73X4odk1/x+eufwwR97y4+g5Tmf5CY/QScNzyMeP6LAOd6G4mBHnfTdt3z7OnxnD+zk/O4YP
                2HxwU/Ce4YjPj19wV3jE+xQ0+fXAK9fHJAgL/VNmRw/+8Saf72UI++/ULD+zqOmaSbpU6k1GQOT2PkayArz2mNsTs2pTWYovd3czlkf+
                vLk9XqbfxDlmvdB6WRzGNH1Gf4a7E/y8xP2Nu96lR1lH1Y9bvwFS5USrcAYAAA==
                """,
            // PrepareBuiltinInstancedMaterial / instVs (vs_5_0)
            "F9DEBA0A96ACD445A592C16E76F288559AFFFA7C21070D69618604D3AE3F4126" =>
                """
                H4sIAAAAAAAC/5VWQUwTQRT9u22h1kaaGo3xYDZGE0gIaSkxmigttFSatN2mWwuc6koLlJQuLksoiQfgYPRiPOABQ4wnLj0qCXcuJsLN
                gzcjFz1zMJzEPzszy9J0G5n2MzN/3n/z5s/fLYnJ0fiPD55HmZNE9sXXgS/K0cQDAQAOvAAe7IfQPrsA0m6Aj2gh9OcTY8kG+vAL34H2
                D9HA8/cU1gFyLoIJh4nvBpqE1ot2B80PtG1D+yYw2+2wRmy/zbpoW39SrxqrqfqSodanq/XZUq6iJ3R1JUQXcJbU1YUKnZGFuFqrpeoz
                GjSbzW3GJQlMPGu7jPsE/8Rs++6zHBQwKGDzLwpsEKB8m2x+is3e7wkUw3HfHHDLRGxJfjZfmTYK2oSm18ojuq6uwkxNU42hxhCKd6ES
                N35iDvl9LXAeM76gUTrK0/y/eEmk4xjLU0jspDejGnq1UcyBxQ0duA8Yl5tx/3bg9rsohrM54STEYcmaRlq/q5PWUXWpwoqmkkpAeUXT
                y9AEuIr3Ljjq/inyeB4b15brBpQW1TIsV+vGIDQFk0N05LiLujLVaV1b0mYMqTffJ42nlbSkzKnlii7FtYXFag0H4dBAGFLK4+xbdnZy
                rjkbDzse9HQDPG/xkxN0o7/R4hdZv858XoY1Y3CQk5VUISVnISvnMyNpKIxNxmU5nwClWLJlqymjrjTjIxz3bc+tpQst0UYX8SOdtVVc
                Tst5LEhlfGzyFYJyiDpCzLwXhCkvuJNvJOuhnwI6F1hO+Jy/D0q4jR6gTyYfE/9TxAVx7GJ6Z3F+LAUszRXEkrlAcywS3C2EBtlT7mOx
                vjXJutk+TLG1znohRnOC+fAdA+UrXqNrqLOL78fxgwCXOQ7X3XauLnaO5BW6jli/DdvF34Mcv3PzPB5sGriPx7lscajVS3CEq+ixcNb7
                dZDxiDa/qc/GLTrgyHjH1wYnWTmxauZPz3kcInxBvkeQ9RtUP5lw/QR32wEntOBGHXDieZx1r0mR4ViP9expvXPMX7fO76wlDs/ao8MZ
                h7kX1kgk8mmYG/cdHvij3EwdEj0/aS+Fs9j+d4fDxH7t5aOshi61q8NIJBIl/futrWFTI6vvVo338EwbbE0wfwzWoihKUAojhU2cXbc9
                0+T/hCC7V17LF2kXxTu1f/k27JrMCAAA
                """,
            // PrepareBuiltinInstancedMaterial / instShadowVs (vs_5_0)
            "52CAE6B62262BDF3142E191C6E3996B67D498EBC24D59C5093925404E692E8E2" =>
                """
                H4sIAAAAAAAC/5VUz2sTQRR+u/nREIsNFUFEdA4eWhBpQhAPImmziQkkTcjGmJ7iNrtpU7a7YbOhza3ePImIx96UXuK10IteWsQ/waMn
                8eCpiOLF+iYzs25sEugkb+fNe9+89828mVHqK+mPv7O/vko/Xr25U3xXuVX/IAHAlzBACPskSiEAcIJyIwigoL2iZLIxHOMfPgPrH6BA
                6M8ZPAP4JlNMPE5t11AIygLKbZRZYG0fxjeJy+EUH5XjMX7Z539std1+3uq6mtVsWxuNsuEojrazxBw4yjratsFG1JHWTDNvtWwYDAb7
                PAahn9i/+Ifc/hI/KV/eY74H36UROOQkrsQYN5OPz7D5+x4l0SitbxlNt2o/sR1TX3YcrQ8t09bc5G4SSQUwQxB/qQn7pmHsIx4/xffi
                09R8Rc112ru1MnixYUpsXWZ6kMfek8fHfiszjIg2CXeE9ggwoe1EnsZ1ResavJhGXgF9x3Z0GABcwXpIE3n3ZTFfzE3bPcuFRkfTode2
                3AQMpGEMeWKM9+gqtpuO3bVbLlmoLJJcQS0QdVPTDYek7e1O20QlvnQ3Dnn10WqHnwW6rrIvToD3czMAa//Z6QoCqKxzW4TbhucZlXJJ
                zVfzpVWoZurpUqmigFpr+LajhHnLHE/n3vfdFy8vijIuL15IjHY+Bd4DNZepE5muQ4LniN2KgLQWgWD2BfES4FqGY4nXXIzFXWxgCifG
                bgXVE6hT+1PEzaMuOG/g+JTEPN4GxRKG3cSlUdxNhM7zGxblc6N7xKveIsCM5+e9lGL7gnsSPQUWr3aV+ZBnWOQT+ATAJYFDf9AfK8zX
                kb3M/Iid9WHD4g0S+IPro3jgHPw2MS/gm4dcIx7XkMfVe9sSvrUI+5AfnON3Dkf5HUTH4MhoHsrn59wo7h6+8KImWV7Hh0hJrS5XX/O3
                XdQixOsq+87iRdpF8ZPaX84R8lrgBgAA
                """,
            // PrepareUrpInstancedMaterial / nonInstVs (vs_5_0)
            "D33078E30D4F292FF72E7F4507ECAADA15FAFD3EC1263CF71D37F64A1E730967" =>
                """
                H4sIAAAAAAAC/5VVz2sTQRR+u5tfVrFrQRDxsIqHelETgoiItMlmbSHJhuw2jUKJa7ttUhK3bleMoFCLoHhQD+LFnsUSED3Vg8ceevCP
                8CQoXuxBPFnfZGa2m5C19pWXN/O9b9775sdStZrJvpK/b304+Wnq9bnNmW/Pp68LAHAjDhDFmEb/IQK0JYBIBGAzBlBWc9p7xBCCLaDx
                MjpE/+zAQ4DHIuEkkwQ7hq6gj6KfRj8E1NZgsAnM1/+RI74xIC8G8lO3Gt69ku2qrnXXn2iu1bL9WcHybLdhNbtayB5kXPgiUG+d1TqB
                hccC+AbDTcTlAP5EoHGMaXnL5jtowfhZoJy9eF8QXwHag/B+h/DukA3V9JuL9qxnOtOO25yD+aZjeel2GjqdjoS7i+BfmK0JvEZ3renQ
                UgzLNxbqXstaMkxWFPcuoYfX+4n1VPH/zoL2wKtwG+1KCTr32bq99lzLWMt21mk6LhQas66z7Mx7ymj5jDKRN/KKUbfmbFfJOq2lRhMH
                yfNnk9CZNK4WH+FaojyBXg9ollgcxnd/uw8nEuKIt/twkcU243C86/hT0o1Jc1IvQlEvF8bzYOaqWV0vq+RO9BAtQlALujdIS4LiQr8W
                /Lge9PElVseo1Hw5vo6sntfL0DEmctWPWKCEFd8hdzEBwjWUpj1TunUOoPO5wDTzOf/matjKlenXwMccT+GY6FjANduK7O/TJjxF9scp
                HItsTHgSPReRYBfxmLbZ11Y5SiPXR9anAIZ4nuPEYkyTdpjGQTxS/83xXh4E+nGM86WAHtK7Et3NC316hADe1ROoGcbr6hkawFN6+xAd
                v4Z7eThLjPAeI6zuKtUdYflTIfkoy2dC8jGaj6/yvNgbVSzBc5dYxHOK8zv2tYr+XRzkd66xN6Kt0F7km/j6dHd8AdvzN8HfHbEreNyG
                OW6+xPERdnbE4uzdB/937Mf2yw+zv6tGww9gBwAA
                """,
            // PrepareUrpInstancedMaterial / instVs (vs_5_0)
            "73890F011D1B48FA33260A532BCB130E74ECD7CD5FE2691B86000EA491FDFE9B" =>
                """
                H4sIAAAAAAAC/5VVT0gUURj/5o/rZpKyGWRQDCFRl9BFIiJC3XVzYXVkdzM9rZO76sS4I7Mj6iEw6VKHkOgSdOgkxp6Dgg4d69YhoSDq
                UESHIvAQdcm+t+9743PdkXr4zfvm+37v937f53uzyfGBxOPVe68uvOv88Oj7w8PPPk78UADg6wGAJpx70TZ0gHF8+YyWwXg2OZhyMIZ/
                0Krw+SIaNP3ZhpsASZ1henpY7CiagXYarYvhgY/n0HgoZJv75Jh9apBXpfzvBnlNyl8p2/5yulzxrfKUXZ4pjJa8pGctdvMEvqU8a660
                F+a58xUeZfCE5Tjp8rQL1efE6yhUKI1Niq+huD5JyyeKf2Oi9Z34b9I5hI92CX9fIaeL1+mo/HUbhzwvMGmFgQXb8e1ypbvf86xloOJY
                HQQwr10vTfl596rrOUWYdlzL713qhWpVw911WVDdeKWIPWpL8y5noljGnpn156z5XJ44sUYNLZzvONbxBDnfUH2/yGe9asVcF9oK8LOo
                YPF9yDek7uV5jGueUryPzsLLfXs0bPmevTQ2Cv9Uc4dGLzrn7tIacxcGrEop4Tqux1sv6u/bp/4XWkBd434fwg1054TSMFwHAqLAjQ1D
                3/esoGA64aV0EoqLrleEKsBh1K2E9mRTE+vF2oS7UPahMG8VYcEu+3GoKjUONZSjE3UN21OeW3GnfeN09owxlMlljNysVSx5RsKdm7cd
                dHq6z/ZAOnd5ZIPOAatrpe5es9HWDHC7wX1vxvhaXVyleY0wIl4zfDygWJTyrIUKOqNmLp1PmyMwYmaH+zOQHxxPmGY2CbmxgtTFqol6
                b9E6xjErfcMCvWh+I71RHlfq9eLH80YdXiMe3D6QFmhKmBkzC9Xc0OD4JAJHkfEtYq9HQZmIgp66a/D7guQTwN9FrSKv0n0SeaGxgFt7
                7fwLJXwRj6PPcJO4Joa+6MEMvm8Z7UEfSmyd0R74cfRV8hlO431T2XwCKWL0RWwhzpYVI+jlKbbFa4CTAkOzguLxJwvOYVsFJ9ahqxLm
                PLpbwHWMHeExxESEzmOEiwMcFDjGAVIuQr1IHeJ5xLZK2Ij4fRL49WO78SBpEDGxTpPWodYowzGusaYAF/yuxYlHleI1fRK3GoJj/npL
                A5wR9CQ4vz/bduMQ0RITe8RoXuX6dUk/w50MwTXV4QZCcJHd/5M2cW5SdO5SKxwXlXBf7uyN4bNZnKmUSnvQnEQ5sbqzhL1vFuc1Urfu
                ErY/l+/P3wf25dy541G6n6p0//9n/C8+bPwFbXE1bugJAAA=
                """,
            // PrepareUrpInstancedMaterial / colorPs (ps_5_0)
            "D7B6FD998E5A547E8592D59ACF2E71C6E7F6829B2309E892F47DD1BD6ED9C3B8" =>
                """
                H4sIAAAAAAAC/5VTz2sTQRR+s2ubNP5oDAj1NgcPFUSSUKQHseomMYHYLdmNBBFjWtcmYsyy3R48VNLSQ0G8edF/IVePnjx5qJcK3rx5
                04seRYjfZGbosNaCDz7mzfu++fa92d1S66bTPbh39vPJ+1/PbH0pHnz4MWREtHeCaArrAhCi8BvIW0TfbaJGqVxZECIVkNJVkUyNx7RN
                lGFCUyiI2hzAgXngAnBKnXkH2PR3MIVPR/DMwDfAItmjeP4YoTWngV8GP6N4ZvAbnX74JIjam0978bN2vbfejfudMFH2wmDN2VwN8pSQ
                JenbvbVosDF4FPP5xkVerXt17nU7D4OIO4N+2IMjL+QvF2g0qnm3lndVz2mga8ym550FYmNuW/GplKwzoy5mtJFsJfQCs9B7d9orrlfz
                a+4y+eWW47qNEjlu3W3QyEUvl5RfWr0n00P3Ag+/E60HMfr3quXWWxxYQb0PPE4TuyvkD7ITvc6FZ2sOY4ay3mxin5d7pvarWbKjrNyL
                vIjcosO66CGA308uPXBXluCxS+VI1io5eV6vJbxyzWXUugh9pPLpxLkq0csdRkOneY60pmKp9bnU6HnYddJ+maTWAvdxf/+ahqiViV68
                p0PvSZ9qRuFNyltEEb+G6cmU55vX55c0zOctcszEE/3m5J1dwR3sKE72PFxCQ8zzb/ivJvcivxv9704n/rF/BTuCP07/P/EHyu61k4gE
                AAA=
                """,
            // PrepareUrpInstancedMaterial / instShadowVs (vs_5_0)
            "D1A5B12E46EA83E525B9C0E1C2A67421C4CD9FF962F3C0B822D4174AF1381FD4" =>
                """
                H4sIAAAAAAAC/5VVz2sTURCe3WzSGIsNtQVRkD14aEGkCUF6EEmbHzbQNqEbYwtK3DabZmu6GzYb2p7UixQE8eDBQ70WJB68FL1K8daT
                Jw/+EdKDBwXrvLx568Ykxb5k8t6b+d7MN/N2Nunl2dTPt42j5x+e/foy82b801joigQA14cAgjgnUF4HAKIKQA3lZQhgKZ3J3kcdfuEr
                8PkWCgR/n8BTPBNgmFiM6S6hqCgTKNdQhoGPPeg/JJKDU2xMDvvYZZ/9rmW6Ozmr6erWmmmtlwuGk3b0rSluwF3W0TcNvmOGlF6v56yq
                De12e498qOwn+tf/Aem/4U/SF/eQajAtd8FhTqJFlHP7SPsTHP65xUiUZ1tm3TWt5tSM4+g7QIS1ml6xtwiSX90w1tyifc926hWo1m3d
                TWwnMHYAFPwMGo8x7iOUXYof7OQRxRwkeCf14h+gTpH5Okl1HZNP476gu465XSpA+3+4vCdfCvk+GuD7u8wxwtsgnILFDwOXTrkDp9ZZ
                bxr0YBi5NFS2bKcCbYCLWA1pIO/PsjgvzqbsluVCuaFXoGVabhzaUseHPNDHOeS1YK45dtOuuurE0qQ6N6/Nq+yKDUdN2ZsNs46L2NSN
                GOS0O4sNeq5YXgWfH0oPRrBHV/7RswwCuFglXZh0nd7ARSGv5Yq5/CIUM8upfH4pDVqp7CtHHuMWCM/OTvt6z4uLku4XF5sbvfWGwJ7S
                5jLLqszykGAXsRthkFbCoGRfqF4AzKWzl+jOxV70dRlDOFHeYWwdxzXTP0TcKK4F53XcH6tRj7fBsCrH1jA1hruK0FHq1gidjTxRvdub
                BBjy7DRLSV4XrEnkGLi/0ji3Ic+QiCfwcYDzAod2xe8rRHlkL3A7Yod92JB4nwn8/uVuPBAHv06cC/jOIdewxzXocfXek3FfLkLf4Qc9
                /HpwjN9+pA9O7Y7D+PwY6cbdxNeQuJMs3eNtpKQVZ4qv6H9C3EWQ7lX2PYtnGWfFDxp/APRX+7wsBwAA
                """,
            // PrepareHdrpInstancedGBufferMaterial / nonInstGbufVs (vs_5_0)
            "8A0A425180AA8C74FD978BD43FED7BA976706D9F50EA2491817045322355E68C" =>
                """
                H4sIAAAAAAAC/51VzWsTURCft0matIiNFUXUw1I81Is0bahSxH4k/Qik3bAbYwpi3LabZss2W163tAUPsbdCEQ9eFIR66SVHFTz4D3hQ
                /BMEDx6VIh6t8/a9FzchqR+TDLNv5vdmfjPvLZsuTqY+fx38kn5++O7FzkHhUuXDZQIAj6MAEbRJ1G8KwHII4A3q9y4APT01/Qp9+IcD
                4PYmKkR+HsNDgH2FYRIJ5ruAqqIOoF5BPQVcHkB7IUL3TogxvV21vZ2cRdPU3AKjYi5btGBS21x0rI0Zx100HaizGkgZPrJ+Ann2BOdP
                mCgX8M8SbsdFvCLWxyhBu0845k+4A/TX0MYF7m0H3CbrpaQtrlpLXt6941JnGcqOa3rJ7STU6/UQdhHGXye5S2QOf2/e5amET7eqOBy7
                upI1dywKm3bVw6wEzuIcO+d8jTkHlb+bx7jCMbLPitIeVyrY1laOuqtzpkftbeB0jXVzyUqZaxY1c+5GKVP1LFrF4+MTYP0T7P8krvew
                3py9RN0Nt+ypA/pVdTZrZFV+K9SUu7ZuO/iQGLyWgIwxM++IexGD5vMPCduLd3+hxc9aj6L/fotfETanGZl8RpuHeU2fm8hCfqqY0jQ9
                zfhrWDMrsKzmjcB9btRETbepyfxGodRIn9Kymo5JjdmpYjLE+BN4j5jVGBDkHJ5+pPr7u8HvwV+zPOxdLmFaGo/7cfnMYiuIO1LjDU4W
                xtiaPVeQtsI5x46AYwrnuJW1GG4IoEfGpZ9Jl6g3fZrbdjiW//BiMw4C9aRP4sXMuqmMK8LuqrUJwScc4MzWhcjvHKSFMwn4fc6Bup1w
                PueeNji1uQ7j+qO3GYerWJ+s0Sfy7vLewiLe3yEeEfHJDvEuHo/uts5GWLxjERkbFRbnFJWzbHAV+CEVelvnrODLPjz88pZU6UMZCyho
                yFPWIuN85j01zpO9B9fxDPvFXEcDuHK5PEZEjRGE6gLDa9T83M+eLow1uIu7GuyVrUdYryJGxF4kS4z8RP4Jrs6Lc5RzP9PynfkXUf5j
                Tzv5BZXkHwaQBwAA
                """,
            // instGbufVs stride 144 (vs_5_0)
            "55563ADAC6270EA305D2DF12117D3647F8033641A955D000D52F88CABD4C8A54" =>
                """
                H4sIAAAAAAAC/51WzW8TRxR/s2s7ths1IVCB2qpaIYRSCaEkRFAh1HzYCVhyspZtTCIOZhOvk42W3bDeKMnNIDj0UnFopbbi0BMXqx9S
                4dY/oBIXDj30glohjlwIFeqhAt543ixD8EbAs97OzHu/eV/7Zrz5hemc1v/029+z1/+e+eSXzMWfDxxkAPBPBiCJ4zhyOwFwCBcuch7l
                5fzMbB5lOseBGM8gQ/L5C7gK8GmCY0ZHuewQsoE8jHwEuR8E3YLexIjv7qHjfK+HXlP05z0n3C54rdDylh1vpV6yg3xgbY5AZdVq2EHN
                ChxrybVbZ11/yXIFnANylusWvKYPnU7nFtkaZhQ80V3yVcJHSfF/j2ph4GNQkZcYTY6Ifcc0sXyBpI4bPIj69Ibjho7XGpkKAmsbKHCe
                CgHMpTV7Oaz6F/zAbUDT9a1wfGscA9bRewJ/cXSDSR/drVVfWCJZ2fawMFirorVtB7DheCEaZbAfaxBv8wHavIJ8k3K8Q/NJnP+B4yPk
                NoheYliASYwxrb1px0bcjySfpPr+GlOnPzWBGSTc/zG4es2xN0uBvzZnhYGzBW9TH1Gayrq1bOesy3ZglfxWveCFduBhm4hi895gaGuv
                uuxgTN/pYp6gOO/oveP8SxcYaS0O9xjlaRDM6T99zz6yWjYdALuQh8amHzSgA933yWLj/kmX++XenL/hhVBftxrdnhiTPaHF2niCNuac
                5cBv+c3QGC5/bpwrVoqGOHlGzr+87rg4GR05PgqFytn5m5Q7z2tVsUPpwUAf9tguOc+gD+Vbu+QajVdJliZsdw9OSmalUC2Y8zBvluem
                ilCdWciZZjkPlVpdqVbHxLiKZI/b+EK5g6K4kPM94uJyNBe5yplFs4xNUzk3s3Bf53cGg38Rs5YGtpiGxOzXhuh7dLYIYs3ozMi1vNvq
                6CYYFLeLnHP5JcQN4VyneFdwvWMMRjHbiOVrJmqscdxnCB2imypLe7NtI3qzR7mp+wARhkaGhy8japLdAWGz9pHQYawp6VPixwA+kDjU
                J1RbKcpl9kOhR2y/gk3Je13ib3/8Oh6UGKRM7tOVfUiZh9JnRuBSXxntKYo1IfJJc1vc3+1slE/0nzJGvjRFzqmWfBWTFoPj82cDPXDG
                6350wjEFh4jskMxxiMZrIseEkiPHHY7BJXfhpmNwKQVnkl/5zpnoj5Q8VxJ3Cmt7uEePNJvNCT6eOPHblyjtu0a6WY180ohnKCl1p2nE
                d9EXUIxR3Qg/ZsCA1EmZRn4kA8mQJhSGkxh6mXwIfbsr/+H7xYnIr/HKtur3JI+TdIz2oiNWqU5Vv6FvHXk38Hrv2/VN8i6kvceeXvQS
                zAjSUeAJAAA=
                """,
            // instGbufVs stride 160 (vs_5_0)
            "6C68B1A344BF4E938E7EE0117E99967422B6179BB1E59368CAA107F1B444EB34" =>
                """
                H4sIAAAAAAAC/51WTWgbRxR+s7uSZTXErkshLSEsobQulGLZJg0lxJYlKxHIXiGpig0FZW2tkjWbXWe1xvZNCQm0l2BoKW3JORf11vre
                Y8GXnEp7KITmkkt6CGnoqekbzZvNxNWatCOeZua9733vZ2ZXKq4sFI4//KP5a+7gi8/e++3P/Fcz+wwAzCxACudZlB8NgBXcfIdyaxSg
                Vlws3UKdjrYHIOZzKJD6+zncAPjU4JhcjutOcC6USZR3UI6BGHdh+GAk+0fYuBwMsWuK/RPfjXbLfjey/XXXv9KqOmExtLenoH7Vbjth
                0w5de81zuhe8YM32BJwDCrbnlf1OAP1+/y5xTTIqgMY+xfoav6pK/APqxWX8Glf0VUaLSeEXaWL7HIc6b/EkWgtbrhe5fncqH4b2LlDi
                vBQCWGsbznrUCC4FodeGjhfY0ezOLCasY3QDP0njNpMxBq6NQDCRrmIVS9gaIuT1M+RjR/D9HPPVHB+bin2u2LtOCFuuzxkYvHGk/1vY
                h+vIsUf9+YHW87j+CecHKD1cG4gzUfZA3EmGjZxH3qL2b04HfR6Rfp7O6a+Efp/UBWaccOf04bhW03W2q2GwsWRHobsDr9Jn0eL6pr3u
                FOxrTmhXg26r7EdO6ON1e7Xe/kL5GJTf04T8ThgCI9mScB8gIANC+DhrHHkP7a5DD5BTLkJ7Owjb0IfBmbLEvB/r0l/6FoItP4LWpt0e
                3ItpeS+0RI4c5rXkrodBN+hE5mTtffNipV4xxZNrFoJrm66Hi9zUhzko1y8s71HtvK6rCg+1AcZG8J4d0vMKRlC/c0iv0XyDdBnCDnxw
                UbXq5UbZWoZlq7aUr0BjcaVgWbUi1JstpVt9C/OqEB/nOKu8w+K8UIpD8uJ6pItDFayKVcM7U7+4uHJf5+8cBk8Rs5EBtpoBo3THHPj3
                MNgqiD2jZ0Xu5buxhWHCcfF2kmuuv4y4CVzrlO8V3D8xx+OcHcTyPRM91jjuFEIn6E2XJd9sz4xP9l1OdR8gxtDM5vl60JPsExCczTeF
                DXNNy5gSPw3wmsSh3VC50lRL6biwI/aYgk3L3wWJv/f2y3hQcpA66acrfjhGf5cxRwUu/bnZy1Ouhqgnw7l4vHvZuJ74N2maYmmKno9m
                6kVOWgKOr5+NDcGZL8fRCccUHCKyE7LGCZpvihoNpUaOO52ASx3CLSTg0grOorjyzJm4HwPcqIL7CLenh9yRTqczx+eZme/Po3bkJtlK
                GsWkGZ+hlLR9TDOexUhIOcZ9I/y0CWPSJnUaxZECpMMxpwicwTOuUQxh7w30336zOhfHNV9wq3HP8DzJxsgXA7F6I9/4kv4ryXcD7/fr
                h/7T/Jeh/Q+fYeMfGOLeTyAKAAA=
                """,
            // instGbufVs stride 192 (vs_5_0)
            "271FF06D6BFB128A0AE0236513B7CA6C614F2382E378A99E88FFD165BE5CE83C" =>
                """
                H4sIAAAAAAAC/51WzWsbRxR/s7uSZdXUH20hLaUsoRTnUiTHJKGEWrZkJSqyV0iyYkNBWUurZM1m11mtsQ09KKY95FJ86KEtOfQUAroU
                2tzae8EX00PPofQvCKWHUJq80bxZT1zJpB3xdt6893sf8+btrArrS/mDn58VpyPzV+vozftrhd0WA4BCGiCB8zzSHwbAZ7g4Rno0DlAt
                LBcfoUxH3RMQ81UkSPzzHO4B9AyOyWa57BySiTSL9D7SBIjxAIYPRvT4DB2noyF6TdGv+W60X/K7ke23XP9Ws+KEhdDezUDttt12woYd
                uvam53SvecGm7Qk4B+Rtzyv5nQD6/f4D8jXLH5mTOI8p1k/4qCjxj6gWn+NjSpFXGDEZYfe1JpbPcajzDk+iubTjepHrdzOLYWjvAyXO
                t0IAa3PLaUX14EYQem3oeIEdze/NY8I6RjfwN2p8wWSMgWk9EJ5IVrYKRSwNOeT7Z+iPneHvt9hf1fGxqFjnsr3vhLDj+twDgzfOtH8b
                69DcttuZwTMLd9HfIdXqR+JzyP+C8xOkHvIG2phIh7xHNSH/DvlPiP8eRN8yLHYOklDR/h3XQdyELvgcneW7+vAzyekCM0W4myNwzYbr
                7FbCYGvFjkJ3D17lLMQx1LbtlpO37zihXQm6zZIfOaGPLflq9f+b8jEov3PG8PyuGgIjvY3CVVCeAkF8fGqc2at216GXzCkVoL0bhG3o
                w+Dc2ci8pw1pL23zwY4fDbpg0Dtzsne0kT7W0MeK2wqDbtCJzNnqBfN6uVY2xdtt5oM7266HTDbzYRZKtWurh7R3vq/bih8qH0yOAdw9
                Jec7GEP53im5RvM9kqUIO7BBpmLVSvWStQqrVnVlsQz15fW8ZVULUGs0lWr1LcyrTP64jyvKPRfnxft8SF5cju7iUHmrbFWxZ2rXl9eP
                dX4vMfgTMVspYBspMIpfmrGDDRBrRu+KXMv7s4mocErcYJLn8puIm0Fep3xv4fqpORXn7CCWr5moscZx7yF0hm7DNNmme2Z8sh9wV8cA
                MYZmlhPfCqxJ+ikIn423hA5zTcqYEj8H8JrEod5QfSVpL8XXhR6xEwo2Kb8dEv/wnZfxoOQgZdJOV+xwjP8uY44LXPK+2VukXA2xnxT3
                xeM9TMf7ib9bcxRLU+R8NBInOWkjcJz/a3IIznw5jk44puAQkZ6Re5yh+UDs0VD2yHHnR+ASp3BLI3BJBWdRXHnmTPTHADeu4C7j8vyQ
                Hul0Ogt8vnjxh49ROnZAuqJGMWnGdyghdR/RjGcxFlKOcd0IP2fCpNRJmUZxJAHJcCwoBJfwjKsUQ+h7A/m332wsxHHNE99q3Es8T9Ix
                ssVArFZfrH9F/6fk3cDrPX3qf89/Gdr/sBk2XgBYz1P8RAoAAA==
                """,
            // instDepthVs stride 144 (vs_5_0)
            "31523D02312904BE6CD7369EBB0E3E1AB0A30583E0A6ADE36347C72EA157C5D6" =>
                """
                H4sIAAAAAAAC/61VPUwUQRR+e3vAgSgXjIkxxGxBDCbGACHGghjglp9LgNuwJ0J17t0tsGTZPff2AiQWp9FYaYxaWBCDDc3FhAJaaxMa
                CwsbjYWljRTGwohvdt5cFu+WWDiXt/PmzTfvb968UxfGUnd3X/e0qq/aeh8NPXj89vNzCQCGEwAtOA8hVeMAP5E0FGy3Acyp4xMqrmXc
                +wJ8HkaClt9HcA+gJ84wAwNMdh5JQepD6kXqBD62oPmQiPZP2GN00GQ/Ftq/6Vj+Ztop+4ZTsJzlnGZ6qmes94O+YhRNb97wLCNvm+VJ
                280bNoczQMqw7bSz5EKtVtsiXX0SOU9jn2xp+NFC9g8oFwp+kiG5JhHTy89difHlEY7wXGFO5MYqlu1bTrl/1POMTSDHWSgEyORXzYKf
                dW+5nl2EJds1/KGNIXRYRutx/EWNh5KwERzNulwTyeZMBxODuZo2Nk0PKpbjo1IJzmIOonV+Qp13kJ5SjHvEjyD/DuevSFXgtSRhAkbQ
                x0SsUY+JuG2Sj1B+dyPy9CHGMUnC/YrA5eYtc13z3NUZw/esDfiX/PDU6CWjYKaMNdMzNLecSzu+6TlYJjzZrDYk1HVSXg7Rp5cy5+Pk
                557c3M+PMscIbVG4byjHZxkQGz/lE+vIKJv0AMy0CsV11ytCDYL7lCL9fiOL8+Jsyq04PuRKRjGoiUFRE7FIHd9Rx4xV8Nyyu+QrfXOX
                lalpfVrhL09JuWsly0ZmoP/qAKT1ydkSvRsWV/g9UXjQhT1n8S85i0BGJk+yBMmCHoCMltHT2XRmFrLjC6lMZk4FfT4XSkcG7WqEZ2ev
                h3pM3S6S2swuNjHU1mgC60KfGl+YCvqCBM8Qu5oAaTEB8YknCq/tWBBLsJboXYi16F85NOEleQdh/CDyTH4bcd3IC5+XcX2oJOt+mwyr
                cOwKhsZwFxHaTd2og852VJX67V1iqt4D1DE0S/jA2nleOg6B65w/x/fQ11ZhU+AHAU4JHO7Hw7paKZaJM3wfsZ0hbKvo3QK/c+E4HsiH
                sEyck0PncLR7Ahej+b5SHSVf4zyeRD2elno89f+NwVC8Qh7EAA0xNOBYDDsdTXDKcTvM5x9dx3HXsBTE3U3Qfd9Al/TsaPYF8qdJP1DN
                tIfW0a85+j/2f4w/g2+zoDwIAAA=
                """,
            // instDepthVs stride 160 (vs_5_0)
            "96EFB35A5F521E5A02B566E787D39D821B766949ACC568D065A37A1B0AC7B073" =>
                """
                H4sIAAAAAAAC/61VTWgTQRR+m2zbtFYbKkL9QRYViSDShCJFirTNNm0gbUISYwpCumm27ZbtbtxsaQuCVdSjFPEg2HMvvdq7R6EXT+LB
                Q7158SIinqxvdt4sW5OUHpzwdt68+d7vzLyo5fHki68b8LjrqjX25eLbK313yhIAPIoAdOA8hPReBhjGxRbSQRdAXp1IPUNZGPcOgM8j
                SNDx5xCeADyQGSYeZ7IBJAUphnQNqRf42IbWQyLaO2aP0X6L/VBg/55luBtpq+Fq1rxhLVZyuqM62togFJa0mu6UNMfQqqbemDTtqmZy
                OAMkNdNMWws27O7ubpOtmEQJ0NgjX2/wkwv436dazOEnGpDnJGJiXM8N8eUhjuC8yoKojK8apmtYjcExx9E2gAJnqRAgW13W592ifd92
                zBosmLbmDq0PYcBh9C7jr914LgkfnmrR5pZIlsmqKSwNGWT5S2hPOsbeJ99eXrewqFjnjLahO7BqWMyCBGeP1T+PdXiINraoPu+IH0X+
                A84HSJvIy4hTkLaA30kJCzmKdtVQs00ddb6RfJTO6Xebel8Kc0yUcCPh1rhKydDXco69PK25jrEOJ6kzL3Ghrs3rSW1Fd7Sc3aikLVd3
                LLxuJ6vtZ4pHpvh+tolvQOYYYa0d7iYC8Fl7xMawfOw91Bo6PSA9rUJtzXZqsAvemUpt4/4eFvpCN2mvWi5U6lrNuxcJcS9CbW3EMa5p
                Y96xG/aCq8TyN5SpTCGj8JerJO2VumEiEx+8FYd0YXKmTu+O5RV8j1QG6MOeNfuPnGUQRqZKsgjJvB6CTC5bSBfT2RkoTpST2WxehUKp
                EihHFv3mCM90hwM9yveLpLbyi00QrTW7wDdXmJooT3l9RYJXiF2OgDQbATn1UvFsbIa8XLy1RO9BrEX/q6ALJ8o7EOMTyDP5HOL6kRcx
                L+L6hxL149YZVuHYJUyN4S4jtJ+6WQ/p9mwq/uldZ6Y+AvgYmqVRxnt16fkB3GbpHN/DWDuFT4FPAJwSONyXg7Y6KZfUGb6P2N4AtlP0
                foHfuXAUDxRDUCb0wgE9HN2OwIVofqpsjlGsMs8n4ufT4efj/+8kAvkKuZcDNOXQhGM57PS0wClH/bCYf/Udxd3GqyDOLkXnfRdDKhTH
                iq+RP032ge5Md2Dd/jW3/4/+H+MvwoFUBnwIAAA=
                """,
            // instDepthVs stride 192 (vs_5_0)
            "38495DD18413E1506D01C1905A0EB82F30F910661B9E1BC2934B4283E68223E8" =>
                """
                H4sIAAAAAAAC/61VP0wTURj/rj2gIErFmKAx5gajuGhLiDoQUmgp1AA924KQkJQrPeDIcYfXa4ANja6GGAcHBiZiwuIAm3E2YdDJGRMn
                E2Pi4GTE79373nnYljD4Lt973/ve7/v7/lxqajD57sPX3m/fH/TfuPv59qzdYksAsB0BaMKxF+mLDDCDkz0kGeW51FD6NcrCuHYIfOxD
                gqbfR/AYYENmmHicybqQFKRupGtI7cDbFtRvEtH+CWuMDuqshwLrE5bhrmesiqtZc4a1UFR1J+VoqzHIL2pl3ZnUHEMrmXpl2LRLmsnh
                DJDUTDNjzduwu7u7Rba6WRf762effL3FTg34P6BaPMUuGpCrEjExrvcqxKdH2IJjlQVRHKwapmtYldiA42jrQIGzVAiQLS3pc27Bfmg7
                ZhnmTVtze9d6MeAwepfxa9SeScKHp1qwuSWSjWZTaSwNGWT5S2hPOsHeJ99eTrewqFjnUW1dd6BqWMyCBBdO1L+EdSiuaOWY18fhEdrb
                pFrtEZ9A/j2Oh0gbyMuooyBtIp8Kcfk28veJfwP83EpY7AQ0gxqq9asjrj3M+QTt5ZVw/T1JhDkmSrjZBrjipKGvqo69NKa5jrEGp9kL
                vg35FW1OT2rLuqOpdqWYsVzdsfBInq7+vygemeLrkuvH1ydzjLDWCKeiHK+4R6zNyCeeVa2i0yXTMykor9pOGXbB23epYdznZaEvdJN2
                1XK9U+CdnR5xdkINbUygjTFjzrEr9ryrdOduKiOj+VGF324laS+vGCYy8ditOGTyw+MrdDdZXsE7S+WDjhaA6X/kLIMwMiWSRUjmvTPI
                qNl8ppDJjkNhaCqZzeZSkJ8sBsqRRb8q4ZnuvcA75vtl57ieX3wo0VqtC7yX+ZGhqRHv7ZHgBWKXIiBNR0BOP1d8I5iLN5foPoi5eCOL
                iHKi/JVifA/yTD6LuE7kRcwLOP+hRP24dYZVOHYRU2O4qwjtpBevjXTbNhR/964zUx8BfAyNUoL/D7AubT+A25y8yNcw1mbhU+B7AM4I
                HK7LQVvNlEv6HF9HbHsA2yz+DwK/c/k4HiiGoEzohQN62FodgQvR+ETZGKBYZZ5PxM+nyc/H/zf1BPIVci8HqMmhBsdy2Gmrg1OO+2Ex
                /+w4jruDR0HsXZr2ux9DyhcGCi+RP0v2gc5Ma2De+DY3/o//j/YHkpyQ8qAIAAA=
                """,
            // DynamicIndexedCb (vs_5_0)
            "2604B1F984D36E74958AE28221B18732E52CAE9EE067D855714E53217E379705" =>
                """
                H4sIAAAAAAAC/5VUQWsTQRR+s0lsCNqmoiCe5uChgoqRIB6KNGYTE0iyS3aN8RTWdmMTkqxMVoxQBK+C4kHEs4gI+QPiLyjiwYt49eZV
                ehBP1jeZmTiJm9K+7Mubee/b731vBtZs3sh//dT9Nvj9ePXiqxPPVt+8+EgAoJcAwAey6CMDYBedxgC+xAHqZqG4jnt84DWIuI4OiT/7
                8ATglMExmQzPnUGn6Gvo59CPg7Ad+N+I5k8j6oZWvzXohI9snxWZ1/enO5N5D2G8IzG76Bva+5wTR4ALWPyp5dV6Q/ZIErHfR9PjA96l
                VfVC1hk1bGj3Ai/MjrLIGYM4/hYZf/ktOVyPD0RglO5FuM+Y/44xrWY4ULN1t+tvhm5wO2C9LZmbrN1AlGZyzBsM2wHr2x4e7lDOCeMx
                wTnJAXP+QA3VziYLhkE7pGv187RUcSrU2fa2fEbzQf9+p4eLzOVLGSg7N2sldRbo1zSemIwrSwC5uTwfcwn/bMspu2WrBjWrXs1VwEI+
                O4KP6HzoZgQfWQZwGq0ppVto5i2rbuLIY6dUaL7n/RDZRWw3CeQOQLz4nE7e5aeh9obct5CapcXN8PVJXHPsPSzv0fRUl89rVNS2Uboh
                dCf35K02TououDnuCkBK1VWe2zHZr7gsYhSO+7uzszjQ+qmcwsc0Pbx3I/GvTub0EC0/0aNxLsJN9KQicHS2D9fxa2UWdxW/NursUvJ8
                r6Mkx825L3lO8oO8k+Tcd+YodlT8IvsL9KHnhGwFAAA=
                """,
            // DynamicIndexedCb / psMasked (ps_5_0)
            "F1BB17BBF23AC2697B4D7225D382A9DC0AF0BC970F3546457006E65658CFAE00" =>
                """
                H4sIAAAAAAAC/3OJcHJe2PH+4sLZNqc25sg358S39zAyMDDosDAwsAJpEyBOYGJg2AHEb4B4AjMDQ5CLq5sKkA1Sl8MAoW2AmIH1/3+G
                RgaGP4wgNYaGIDEJIFYAYg0gVgFiHgYIiGHABExQs0A4NC+zpDIgtcilKLGcYfXq1SD1QCcxtADxByQ9KowQ2gHKd4Hy/wMBMp3BCFFD
                SF0NUPwA1M0g98zAoW4PUPwBkBaAqruBQ10pyB/x/klZqcklIfnh+UU5KQxpOfmJJSYVJiB/MTMwA/3FwoALWDDCzADrDcmHGAUV88lM
                zyjxzEvJTE4thhoLNJQRaCYj0EwmHGb2o5lZlJhXnJZflBuQWJSYW8wA18+AR79vZnJRfnF+WomCRpCmgodPsI9CcEZiSmqRgnN+bkFm
                DpBhaKBnyOAZ7O4XAA0jDpB/oGaAgosZyuYHxQeS+cywdAAkgsPiA/yDPUM8/f0YQlwjnP39g1xA4eYPNFcHqo4DGl/I+mHmAvWHJBal
                p5YANQV7uEbMAYqB3KMOxFkcDIyRHAwsbn0KYPeB1CcJMDALCQiAzU0FGvVJQQBsVgbQCyAxGWAqF2KAiHFB1QExO1wMSjM6QNwGBNww
                M2D28EHYbEzQ/ADTYwfUEhziGDIFmtYZ0fIFA1L+IAeQqw8GAIpyPygsBAAA
                """,
            // DynamicIndexedCb / psUnbounded (ps_5_0)
            "E3390F5F8D17D3FBEF869E1867F84BEC9F440314EFBB8F667483B96B76A5AFB0" =>
                """
                H4sIAAAAAAAC/51SMUvDUBC+NFVqFQ3FwcEhQwcFEQsdRES0TauFamITtYKgsU3blLSR14gKDgrOVcHB/9BdRBz8A+6O4uwgzkK917xI
                UKrgwZd77/i+j7vLk/KJ5MvpZfPiznrsm7FWh52bBAcAQhCgB3McsRMAuEW8IhweICel0lE8U54Fbp5FQE+7DacAHxzlxGK0NoIQEWOI
                KGIA3NiCnxFgXhRrddM5UgwiEf0AWq0W5WNLcIZ482minJvn2V1i9zaGP1c4l/MX7xjrD6xn2s91F9491p/pnhjvqQtvn86xLe9WjYKj
                2Rs2sYpQsmzdiR/G6Vw88DhXELrFNOd5dLSa7VqxWtYsV5xMvWgWjAazRVMOPTn0DHTxPP/mSfR6o2STmqITvdaALz38ol82C8Ru2CVH
                HMuNi0tZNSuqFb1oEDFp1/ZMCw+xqckYZNTFFYXtKETnYR50XTw7D9H/4fPnvXeAH3V9W5HVjJaRV0BL5ZOynJPo3mT0nWC8EPtffr3n
                i3pNJ2XDQZG6lMqfYE1h/GoIuM0QBNNNsdMf5e8KwEcEoeNroNW7KHS8KjgCrY3iK4+AWwszHka/x/O8Bt1zb4C9+TDTzGHLqragXfnm
                9L998O3nP/FfnRef08MmrBAEAAA=
                """,
            // DynamicIndexedCb / psOverWide (ps_5_0)
            "5868D64B3CD5EE7911FA68E5A4D7FE148BBF2ECC7832DCFDA6DED72CB11F031E" =>
                """
                H4sIAAAAAAAC/51TwUobURQ9LxNrUGkHVy6KDBJQQUoDgUopomaiBlInZKZtBIuOycSMJJnyMqKCG0F0py5cdCH+QH7ARRdd9Ru69AME
                xXUhvS/zRgZLKnjhzH1zOefMvW/e00vzma/HF+8yh0fbk+z96O3lrzEGYCoO9FFOE9ZjwBXhhnCmAEU9u5CkteDVEeQPBPR1OjgA/jDB
                SaVEbYSgESYIScIQgljFvxGTXgKfmq6/V3C4zu0dtNttwaeWcEi4i2iSLMiz8l2X7x2KaK6xgPMUb5/qP2XPop/vPXg/qH5NWZW83z14
                22KONWNjyyn7lvfF4/UKqnXP9tO7aTGXAoXmiqNXTLPQo6u1vMBK1vLuZs3PNStu2WlJWzJl5MnIM9bD8/SRJ7ebrarHGwWb240WHvT4
                j/6jW+Zey6v62kRxUlvKm3nNrNkVh2sZr/HNrdMi9fZNCjlzcbkg9ygh5pEeYrsUuX4l/kfEXwnPAT3Mz2sFw8xZOWMZVraUMYyiLvbN
                IN8pyUvI/xXVh76kt2y+6fgkMpeypQuqiX7GCVsJsJUE4gsnWrc/wd9QoQyratfXIat7Te161WgEUXtNp3wYQW1A8iyg/6EmM5tFuP+D
                oUf4nZfB+kVM3odQM0My05qzzuVZZ4/uBSL34znxXF0YfwEc6XjkLAQAAA==
                """,
            // DynamicIndexedCb / psReadSet (ps_5_0)
            "040417DC650B82BF50F63A77B4F274AD78CC109B0FB6D11EEF9659049A0C0C43" =>
                """
                H4sIAAAAAAAC/51TQUsbURCel40mFNGQU0EPe8hBQcRAsD1ISZuNNZC6S3a1EYR0TTbJhiQrLyut4qXgOc2hB3+A4CEHwZOHHvoz2ps/
                wIN4EURI52Vnw2JJxQ58O+8N33w78948pfguE4+c9e5Pjg4vft+dd2dfnTIAkMMAE+hTiE8hgEvENeJYAigo2bUErgWvCZ5fRcDEYABf
                AR6Y4CSTIvZSaCHmEQnEFHi2A39biLQENtu2e6BZXOHmZ+j3+4KPJcEx4iaQk2CeT9Neof0ALejrzOM8xTvC+E+qWdRzMob3A+NX6GOk
                92sMb1/0UVJ3G1bZNZyPDm9WoNp0TDf1JSX6kkDCvsIwzl4zX2OYazieFMXydq3u5toVu2x1SBZFGWoy1AyN0fz2SJOb7U7V4S3N5Gar
                A6N8+Ef+B7vMnY5TdeX5woK8ntfzsl43KxaXM05rz27iIrm8lISc/n5Do7OMin5IQxyXROsZcR8BfcmfA/zoWyVN1XNGTt0AI1vMqGpB
                Eeemou4i8aJ0X8F8XxfzDZPXLBeT9PVssYcxjWaxEQW2HYXwWlce1jeN2I2BFI/FhroWSt3K3g3XsQURm8Mpj9OtvyCeARAZxciztFfb
                Cpbna+B/JkP0BnzeG6TpxlvjO803C7wFCJwVg+cZe+T/1/4A7ylwISAEAAA=
                """,
            // UnityLightDataBoundedLoop (vs_5_0)
            "655E8036007F00F743F44686C22A9827C9933B6C8AB79C9B67DBE323C788B3FA" =>
                """
                H4sIAAAAAAAC/8VUT2sTQRR/s0lsqGKDVFBBmIOHCkWM5GChSGM2MYEku2TXGE9hbRObknRlsmKEIujRQ/HgwYMHD+IlX6DfwCJ+Dz1q
                QfEg1jc7M+ls3JTefNnH2/feb37vz4Q1W7cLnz6ufN39dW7v7eXfmYvPvv8gALCfAsAHcqgjA31UmgBYxmDDLJZW0ccH3oCwq6iQ+nMI
                zwEWDY7JZnnsAipFXUK9gnoGhOzAv0I0fRmTN7T83e1e8NTusBLzBp2JZzLvCYx3JGYfdU07zzlxBFjG5Dst/k3aNVkjTYR/iKLbx7xK
                u+YFrDdq2tDt+16QG+WQMwFJ/M0Sfvg9OVmNPSIwqu9ZuM8Yf4U2o2Y4tmfrwVZnPXD9ez7rb8hY+O76IhWJMW972PXZwPZwuUM5J4zH
                BOckx8z5BXuo9daZP/S7AV1qXKXlqlOlzqa30WG04A8e9fr4kr1+LQsV5069rHaBelPjSUi7MAeQn4rzMecwbltOxa1YdahbjVq+Chby
                2TF8ROdDNeP48IDTbE8o3WKrYFkNE0ceO+ViK4mkNiLxrw1baSD3AZKlXRqe5dtQviH9NlKzjLgZ9c6xDzF9QDOTvjo8R0VuE1s3RN/p
                A3mrzfPCKm6OuwEwr/IqzuWUrFc6K2wcjuuHS1EcaPVUTOETWj+8djN1lCdT/RAtHvajcc7Chf3Mx+BotA7v4+dCFMf7YtqeQt4X0T2p
                vIqrPYVY42hP6g4UTu1Jx91CWsfNu6/lN0zx8fs+PfUN+x/yF1fnbXLIBQAA
                """,
            // UnityLightDataBoundedLoop (ps_5_0)
            "310EE4920ECCD171466A3AED6B51B045C15A78034ED04809FABC9A8E9ADA4CC7" =>
                """
                H4sIAAAAAAAC/51Uz08TQRR+u1ugoNHKwRgkuhoPaIyhimgahUJLpabShl0UTs3SLrCk7ZrtEjUhETkSY4jhIMZ4MCaa9OLRo9444P/A
                3YvxTILfdN/iAgUbX/plZt7v981Ok5PDie8r9193b5x/9+nn8pSc/5iQiGixlagFax/QrRC5wGdgC8rx5EhqSybCj96Qt94BqGVnh14Q
                fZWFTzQqdGcAFegBLgHHyZNFaiwSY6WBTQ7YJyqW+yxnOinHKJu7p6RjPKHaIvtsAJFAvMhZnwnGrYD+F68RrhGRvPMOJLjmh4pFy7Xs
                ilHKWLNzbjVhL1RcminZhttHtZpECuqG6DBpQ95tzh1nXbfcuFZc9nz+5adDv9pE7zaMX5rwew7jN74z4bd2SN0FwXg+Oz1vFlzdfmQ7
                pSIT8VRQUVPARegILiKyn6Meq9teqj06x6hUZ2ynnDNwyVU21ZlPGq4RPKcrRatgVgN3IB9xBw+sgmNX7RlX7Rm/rI5mtIyqzRlF01ET
                dvmxVcIm2nstSmnt3liOeQgDtwPfqML7k0AykF9hexugPcznslpaT2fHSB+ZTGSz40nBTRZ5r7JfmLkOxvt5Ea8bzqzpIkgbHZnsRSOi
                n5fAfJikm3hcnXXvpcGDkzavmyIKpV6pu7NNhb2zmPsEYKKt36r3kuZAh9DfIGrv5NfVsfR3gq4lL+4YcBbPbdeH136MPM17OX6wm160
                cAH0LbPPlX3x+KqUGO+lBn5S3ONwAjZRW9pnE72dQnt+HOZslfl/qYP9U+9Xya9xHXNe5H0skOfH5ubdLj6fQ63hBn2IXKex9Kvggfnz
                Y6Lgwecmxpy1c5yQWzgOq3tn57oD3poZFFx+UPdy+XZ9fcC/V2wkTR/S17yZ6zVCfMchPgf/U5sV5T9iGskfPjVCWXwGAAA=
                """,
            _ => throw new InvalidDataException($"Missing DXBC fixture for {target} {entry} ({digest}).")
        };

        using var inputStream = new MemoryStream(Convert.FromBase64String(gzipBase64), writable: false);
        using var gzip = new GZipStream(inputStream, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }
}
