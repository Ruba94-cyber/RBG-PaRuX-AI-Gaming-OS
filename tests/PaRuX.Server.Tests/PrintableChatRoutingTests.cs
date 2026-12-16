using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableChatRoutingTests
{
    [Theory]
    [InlineData("Crea un file STL per un supporto da telefono largo 80 mm")]
    [InlineData("Mi crei un gancio per le cuffie da stampare in 3D?")]
    [InlineData("Disegnami un modello 3D di una scatola con quattro scomparti")]
    [InlineData("Vorrei un fermacavo stampabile in 3D per la scrivania")]
    [InlineData("Design a 3D printable desk tray, 120 x 80 mm")]
    [InlineData("Make me an STL of a wall hook")]
    [InlineData("Crea una clip per un cavo da 5 mm")]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick")]
    [InlineData("Create an STL for a cable clip for a 5 mm cable")]
    [InlineData("Crea un file STL per un supporto inclinato per un telefono largo 72,5 mm e spesso 8,5 mm")]
    public void A_request_for_a_printable_object_goes_to_the_3d_route(string text) =>
        Assert.Equal(RouteKind.PrintableModel, RouterService.Classify(text));

    [Theory]
    [InlineData("Quale stampante 3D mi consigli?")]
    [InlineData("Dammi idee di oggetti da stampare in 3D")]
    [InlineData("How do I export an STL from Blender?")]
    [InlineData("Genera un'immagine di un modello 3D")]
    [InlineData("Scrivimi uno script Python che crea un file STL")]
    [InlineData("Analizza questo file STL")]
    [InlineData("Crea un documento da stampare")]
    [InlineData("Voglio ridimensionare il mio file STL")]
    [InlineData("I need to repair my STL")]
    [InlineData("Ho un file STL, vorrei aprirlo")]
    [InlineData("I want to know what STL means")]
    [InlineData("Make my STL print faster")]
    [InlineData("How do I create a cable clip for a 5 mm cable?")]
    [InlineData("Crea una clip per un cavo da 5 mm oppure spiegami come fare")]
    public void Questions_ideas_pictures_and_code_keep_their_own_route(string text) =>
        Assert.NotEqual(RouteKind.PrintableModel, RouterService.Classify(text));
}
