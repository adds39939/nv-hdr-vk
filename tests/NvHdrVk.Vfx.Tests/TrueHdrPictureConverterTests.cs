using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx.Tests.Support;

namespace NvHdrVk.Vfx.Tests;

/// <summary>TrueHDR for pictures in ordinary memory: the same pixels as the effect gives for pictures on the GPU.</summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public class TrueHdrPictureConverterTests
{
    private const int Width = 640;
    private const int Height = 360;

    [Fact]
    public void A_picture_converts_to_what_the_effect_writes_for_it_also_in_place_and_after_a_change_of_settings()
    {
        Hardware.Need();
        var picture = ProbeFrame.Rgba(Width, Height);
        uint[] viaEffect, viaEffectDim;
        using (var rig = new Rig(Width, Height))
        {
            rig.Stream.CopyImageFromHost(picture, rig.Input.AsImage());
            using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
            effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
            viaEffect = rig.ReadOutput();
            effect.Apply(HdrSettings.Default with { PeakNits = 500, MiddleGrey = 20 });
            effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
            viaEffectDim = rig.ReadOutput();
        }

        using var context = CudaContext.RetainPrimary();
        using var converter = TrueHdrPictureConverter.Create(context, Width, Height, HdrSettings.Default);
        Assert.Equal((Width, Height, Width * Height), (converter.Width, converter.Height, converter.PixelCount));
        Assert.Equal(TrueHdrParameters.From(HdrSettings.Default), converter.Parameters);
        var hdr = new uint[picture.Length];
        converter.Convert(picture, hdr);
        Assert.Equal(viaEffect, hdr);
        Assert.InRange(converter.LastRunNanoseconds, 1_000, 100_000_000);

        // Again: nothing of the first run is left to change the second.
        Array.Clear(hdr);
        converter.Convert(picture, hdr);
        Assert.Equal(viaEffect, hdr);

        // The same memory for the picture and its conversion.
        var inPlace = (uint[])picture.Clone();
        converter.Convert(inPlace, inPlace);
        Assert.Equal(viaEffect, inPlace);

        converter.Apply(HdrSettings.Default with { PeakNits = 500, MiddleGrey = 20 });
        Assert.Equal(500u, converter.Parameters.Luminance);
        converter.Convert(picture, hdr);
        Assert.Equal(viaEffectDim, hdr);
        Assert.True(Hdr10Picture.Measure(viaEffectDim).MeanLuminance < Hdr10Picture.Measure(viaEffect).MeanLuminance);

        // A peak above the 1,000 nits the effect writes: its picture for 1,000 and half the middle grey, multiplied up.
        converter.Apply(HdrSettings.Default with { PeakNits = 2000, MiddleGrey = 40 });
        Assert.Equal((1000u, 20u, 2.0), (converter.Parameters.Luminance, converter.Parameters.MiddleGray, converter.Scale.Gain));
        converter.Convert(picture, hdr);
        Assert.InRange(Hdr10Picture.Measure(hdr).MaxChannel, 1900, 2040);
        converter.Apply(HdrSettings.Default with { PeakNits = 1000, MiddleGrey = 20 });
        Assert.True(converter.Scale.IsIdentity);
        var multiplied = new uint[picture.Length];
        converter.Convert(picture, multiplied);
        new TrueHdrScale(1000, 20, 2.0).Apply(multiplied);
        Assert.Equal(multiplied, hdr);
    }

    [Fact]
    public void Pictures_of_another_size_are_refused_and_a_disposed_converter_says_so()
    {
        Hardware.Need();
        using var context = CudaContext.RetainPrimary();
        var converter = TrueHdrPictureConverter.Create(context, Width, Height, HdrSettings.Default);
        var right = new uint[Width * Height];
        Assert.Throws<ArgumentException>(() => converter.Convert(new uint[(Width * Height) - 1], right));
        Assert.Throws<ArgumentException>(() => converter.Convert(right, new uint[(Width * Height) + 1]));
        converter.Convert(right, right);

        converter.Dispose();
        converter.Dispose();
        Assert.Throws<ObjectDisposedException>(() => converter.Convert(right, right));
        Assert.Throws<ObjectDisposedException>(() => converter.Apply(HdrSettings.Default));

        Assert.Throws<ArgumentOutOfRangeException>(() => TrueHdrPictureConverter.Create(context, 0, Height, HdrSettings.Default));
        Assert.Throws<ArgumentNullException>(() => TrueHdrPictureConverter.Create(null!, Width, Height, HdrSettings.Default));
    }

    /// <summary>
    /// Creating and disposing converters gives back what they took: every CUDA object of theirs is released (each
    /// holds a reference to the context, so none left behind shows there), and the GPU's free memory does not keep
    /// falling (which is what the effect's own memory, the SDK's to free, would show in).
    /// </summary>
    [Fact]
    public void Converters_created_and_disposed_in_a_loop_do_not_use_up_the_gpus_memory()
    {
        Hardware.Need();
        using var context = CudaContext.RetainPrimary();
        var picture = new uint[Width * Height];

        // The first few leave the SDK's own pools filled; after that there is nothing more to keep.
        for (var i = 0; i < 3; i++)
        {
            using var warm = TrueHdrPictureConverter.Create(context, Width, Height, HdrSettings.Default);
            warm.Convert(picture, picture);
        }

        // The card's free memory is everybody's: a game started by another test while this one counts (the Proton
        // tests start several) takes hundreds of MiB of it, and gives them back when it ends. A leak shows in every
        // round; a neighbour taking in one, and a round in which more was free after than before is a neighbour
        // giving back, which says nothing of this process and is not counted.
        var references = context.ReferenceCount;
        var least = long.MaxValue;
        for (var round = 0; round < 6 && least >= 64L * 1024 * 1024; round++)
        {
            context.Synchronize();
            var before = context.MemoryInfo.FreeBytes;
            for (var i = 0; i < 20; i++)
            {
                using var converter = TrueHdrPictureConverter.Create(context, Width, Height, HdrSettings.Default);
                converter.Convert(picture, picture);
            }

            context.Synchronize();
            Assert.Equal(references, context.ReferenceCount);
            var lost = before - context.MemoryInfo.FreeBytes;
            if (lost >= 0)
            {
                least = Math.Min(least, lost);
            }
        }

        Assert.True(least != long.MaxValue, "in none of six rounds was the card's free memory the same or less after: other programs were giving back all the while");
        Assert.True(least < 64L * 1024 * 1024, $"{least / (1024.0 * 1024):F0} MiB less free after 20 converters, at the least of the rounds counted");
    }
}
