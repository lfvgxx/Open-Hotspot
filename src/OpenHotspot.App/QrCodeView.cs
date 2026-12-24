// Pintado del QR de unión Wi-Fi (fase 2, bloque 2).
//
// Recibe la matriz del Core (WifiQrCode.Create, sin zona tranquila) y la
// dibuja con la zona tranquila de 4 módulos claros que exige el estándar:
// sin ella muchos lectores no reconocen el código. Módulos siempre negros
// sobre blanco, también en tema oscuro, y tamaño de módulo entero para que
// los bordes queden nítidos (sin escalado borroso que confunda a la cámara).

using System.Windows;
using System.Windows.Media;
using OpenHotspot.Core;

namespace OpenHotspot.App;

/// <summary>Elemento que pinta una <see cref="QrCodeMatrix"/> con quiet zone.</summary>
internal sealed class QrCodeView : FrameworkElement
{
    /// <summary>Módulos claros alrededor de la matriz (estándar QR).</summary>
    public const int QuietZoneModules = 4;

    public static readonly DependencyProperty MatrixProperty =
        DependencyProperty.Register(
            nameof(Matrix), typeof(QrCodeMatrix), typeof(QrCodeView),
            new FrameworkPropertyMetadata(
                null, FrameworkPropertyMetadataOptions.AffectsRender));

    public QrCodeMatrix? Matrix
    {
        get => (QrCodeMatrix?)GetValue(MatrixProperty);
        set => SetValue(MatrixProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Tamaño natural: cómodo para escanear desde la pantalla. La XAML
        // puede fijar Width/Height; si no, esto manda.
        double side = double.IsInfinity(availableSize.Width)
            ? 208
            : Math.Min(availableSize.Width, 260);
        return new Size(side, side);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        QrCodeMatrix? matrix = Matrix;
        if (matrix is null)
            return;

        int totalModules = matrix.Size + QuietZoneModules * 2;
        // Módulo entero: el QR ocupa lo que puede sin fraccionar píxeles.
        double module = Math.Max(
            1, Math.Floor(Math.Min(ActualWidth, ActualHeight) / totalModules));
        double side = module * totalModules;
        double offsetX = (ActualWidth - side) / 2;
        double offsetY = (ActualHeight - side) / 2;

        // Fondo blanco completo, zona tranquila incluida.
        drawingContext.DrawRectangle(
            Brushes.White, null, new Rect(offsetX, offsetY, side, side));

        // Módulos oscuros, fusionando rachas horizontales en un rectángulo.
        for (int y = 0; y < matrix.Size; y++)
        {
            int x = 0;
            while (x < matrix.Size)
            {
                if (!matrix.IsDark(x, y))
                {
                    x++;
                    continue;
                }
                int runStart = x;
                while (x < matrix.Size && matrix.IsDark(x, y))
                    x++;
                drawingContext.DrawRectangle(
                    Brushes.Black, null,
                    new Rect(
                        offsetX + (runStart + QuietZoneModules) * module,
                        offsetY + (y + QuietZoneModules) * module,
                        (x - runStart) * module,
                        module));
            }
        }
    }
}
