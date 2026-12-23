using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Sanakan.Database.Models;
using Sanakan.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Artifacts
{
    public class AnimatedCardRenderTests
    {
        private static string MakeAnimation(string name, int width, int height, int frames)
        {
            Dir.Create();
            var path = $"{Dir.LocalCardData}/test_anim_{name}.webp";
            using var image = new Image<Rgba32>(width, height);
            for (int f = 0; f < frames; f++)
            {
                using var frame = new Image<Rgba32>(width, height, new Rgba32((byte)(f * 40), 90, (byte)(255 - f * 40)));
                frame.Frames.RootFrame.Metadata.GetWebpMetadata().FrameDelay = (uint)(40 + f * 10);
                image.Frames.AddFrame(frame.Frames.RootFrame);
            }
            image.Frames.RemoveFrame(0);
            image.Save(path, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
            return path;
        }

        private static Card NewCard(ulong id, string picture, Quality quality = Quality.Broken) => new Card
        {
            Id = id, Name = "Postać", Title = "Tytuł", Character = id, Rarity = Rarity.SS, RarityOnStart = Rarity.SS, Dere = Dere.Tsundere,
            Attack = 50, Defence = 20, Health = 400, Image = picture, CustomImage = picture, IsAnimatedImage = true,
            FromFigure = quality != Quality.Broken, Quality = quality,
            CreationDate = new DateTime(2024, 5, 1), Tags = new List<Tag>(), Relation = new List<TagCardRelation>(),
        };

        [Theory]
        [InlineData(448, 650)]
        [InlineData(300, 420)]
        public async Task AnimatedCard_KeepsEveryFrameWithItsDelay(int width, int height)
        {
            var card = NewCard(1, MakeAnimation($"{width}", width, height, 5));

            using var image = await new ImageProcessing(null, null, true).GetWaifuCardAsync(card);

            Assert.Equal(5, image.Frames.Count);
            for (int f = 0; f < 5; f++)
                Assert.Equal((uint)(40 + f * 10), image.Frames[f].Metadata.GetWebpMetadata().FrameDelay);

            // the frames differ, so each is drawn from its own source frame
            using var rgba = image.CloneAs<Rgba32>();
            Assert.NotEqual(rgba.Frames[0][240, 300], rgba.Frames[4][240, 300]);
        }

        [Fact]
        public void CardImageSaveError_TellsTheLimits()
        {
            var still = Sanakan.Services.PocketWaifu.Waifu.CardImageSaveError(NewCard(3, null), false);
            Assert.Equal("Nie udało się zapisać obrazka! Plik może ważyć najwyżej 40 MB, mieć do 8192 px na bok i format png, jpg, gif lub webp.", still);

            var animated = Sanakan.Services.PocketWaifu.Waifu.CardImageSaveError(NewCard(3, null), true);
            Assert.StartsWith(still, animated);
            Assert.EndsWith("Animacja może mieć łącznie do 128 mln pikseli (szerokość × wysokość × liczba klatek), czyli przy 448×650 około 439 klatek.", animated);

            var ultimate = Sanakan.Services.PocketWaifu.Waifu.CardImageSaveError(NewCard(3, null, Quality.Lambda), true);
            Assert.EndsWith("czyli przy 475×667 około 404 klatek.", ultimate);
            Assert.True(ImageProcessing.FitsPixelBudget(475, 667, 404));
            Assert.False(ImageProcessing.FitsPixelBudget(475, 667, 405));
        }

        [Fact]
        public async Task MovingProfileHeader_KeepsEveryFrameWithItsDelay()
        {
            var header = MakeAnimation("header", 750, 160, 6);
            var layout = Sanakan.Services.Profiles.ProfileCatalog.Default();
            layout.Header = new Sanakan.Services.Profiles.SlotImage { Image = 1 };
            layout.Animate = Sanakan.Services.Profiles.ProfileLayout.AnimateHeader;
            var data = new Sanakan.Services.Profiles.ProfileRenderData { Nick = "gracz", ImagePath = id => id == 1 ? header : null };

            using var image = await new ImageProcessing(null, null, true).GetLayeredProfileAsync(layout, data);

            Assert.Equal(6, image.Frames.Count);
            using var rgba = image.CloneAs<Rgba32>();
            for (int f = 0; f < 6; f++)
            {
                Assert.Equal((uint)(40 + f * 10), image.Frames[f].Metadata.GetWebpMetadata().FrameDelay);
                Assert.Equal(new Rgba32((byte)(f * 40), 90, (byte)(255 - f * 40)), rgba.Frames[f][700, 10]);
            }
        }

        [Fact]
        public async Task OmegaCard_WithOtherFrameCount_IsDrawnStillOverTheMovingBorder()
        {
            var card = NewCard(2, MakeAnimation("omega", 475, 667, 7), Quality.Omega);

            using var image = await new ImageProcessing(null, null, true).GetWaifuCardAsync(card);

            Assert.Equal(120, image.Frames.Count);
            using var rgba = image.CloneAs<Rgba32>();
            // the middle shows the first frame of the picture all the time
            Assert.Equal(rgba.Frames[0][237, 330], rgba.Frames[60][237, 330]);
            Assert.Equal(new Rgba32(0, 90, 255), rgba.Frames[60][237, 330]);
        }
    }
}
