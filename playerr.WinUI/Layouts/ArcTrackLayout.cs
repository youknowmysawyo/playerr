using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI.Layouts;

/// <summary>
/// Виртуализированная дуговая раскладка.
/// Положение и прозрачность реализованных строк вычисляются композитором
/// из общего ScrollOffset; UI layout обновляется только при изменении
/// диапазона виртуализации.
/// </summary>
public sealed class ArcTrackLayout : VirtualizingLayout
{
    private const double ItemWidth = 470.0;
    private const double ItemHeight = 96.0;
    private const double ThumbnailRadius = 38.0;
    private const double TrackPathRadius = 362.0;

    private const double CenterX = 750.0;
    private const double CenterY = 750.0;
    private const double StartY = 402.0;
    private const double EndY = 1002.0;

    private const double FadeStart = 350.0;
    private const double FadeEnd = 500.0;
    private const double CacheRows = 1.0;

    private double _verticalOffset;
    private int _realizedItemCount;
    private int _realizedFirstIndex = -1;
    private int _realizedLastIndex = -1;

    private Compositor? _compositor;
    private CompositionPropertySet? _motionProperties;

    private readonly ConditionalWeakTable<UIElement, RowAnimationState>
        _rowAnimations = new();

    private sealed class RowAnimationState
    {
        public required CompositionPropertySet IndexProperties { get; init; }
        public required CompositionPropertySet PositionProperties { get; init; }
        public required CompositionPropertySet GeometryProperties { get; init; }

        public required ExpressionAnimation DistanceAnimation { get; init; }
        public required ExpressionAnimation HorizontalDistanceAnimation { get; init; }
        public required ExpressionAnimation VisualDistanceAnimation { get; init; }
        public required ExpressionAnimation TranslationAnimation { get; init; }
        public required ExpressionAnimation OpacityAnimation { get; init; }

        public int ItemIndex { get; set; } = -1;
    }

    public CompositionPropertySet MotionProperties =>
        _motionProperties ??
        throw new InvalidOperationException(
            "Composition layout is not initialized.");

    public void InitializeComposition()
    {
        if (_motionProperties != null)
            return;

        _compositor = CompositionTarget.GetCompositorForCurrentThread();
        _motionProperties = _compositor.CreatePropertySet();
        _motionProperties.InsertScalar("ScrollOffset", (float)_verticalOffset);
        _motionProperties.InsertScalar("SpinAngle", 0.0f);
    }

    public void SetSpinAngle(double angle)
    {
        _motionProperties?.InsertScalar("SpinAngle", (float)angle);
    }

    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            if (!double.IsFinite(value) ||
                Math.Abs(_verticalOffset - value) < 0.000001)
            {
                return;
            }

            _verticalOffset = value;
            _motionProperties?.InsertScalar("ScrollOffset", (float)value);

            if (_realizedItemCount <= 0)
            {
                InvalidateMeasure();
                return;
            }

            GetRealizedRange(
                _realizedItemCount,
                _verticalOffset,
                out int firstIndex,
                out int lastIndex);

            if (firstIndex < 0 || lastIndex < firstIndex)
            {
                if (_realizedFirstIndex >= 0)
                    InvalidateMeasure();

                return;
            }

            // Measure нужен только когда скролл выходит за текущий
            // виртуализированный диапазон. Внутри диапазона Composition
            // перемещает строки без повторных Measure/Arrange.
            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < 0 ||
                firstIndex < _realizedFirstIndex ||
                lastIndex > _realizedLastIndex)
            {
                InvalidateMeasure();
            }
        }
    }

    public double TrackSpacing => (EndY - StartY) / 6.0;

    public double TrackPathRadiusValue => TrackPathRadius;

    public double GetMaximumOffset(int itemCount)
    {
        return Math.Max(0, (itemCount - 7) * TrackSpacing);
    }

    protected override Size MeasureOverride(
        VirtualizingLayoutContext context,
        Size availableSize)
    {
        _realizedItemCount = context.ItemCount;

        GetRealizedRange(
            _realizedItemCount,
            VerticalOffset,
            out int firstIndex,
            out int lastIndex);

        _realizedFirstIndex = firstIndex;
        _realizedLastIndex = lastIndex;

        if (firstIndex >= 0 && lastIndex >= firstIndex)
        {
            var itemSize = new Size(ItemWidth, ItemHeight);

            for (int index = firstIndex; index <= lastIndex; index++)
            {
                UIElement element = context.GetOrCreateElementAt(index);
                element.Measure(itemSize);
            }
        }

        return new Size(1500.0, 1500.0);
    }

    protected override Size ArrangeOverride(
        VirtualizingLayoutContext context,
        Size finalSize)
    {
        int itemCount = context.ItemCount;

        if (_realizedItemCount != itemCount)
        {
            _realizedItemCount = itemCount;

            GetRealizedRange(
                itemCount,
                VerticalOffset,
                out _realizedFirstIndex,
                out _realizedLastIndex);
        }

        int firstIndex = _realizedFirstIndex;
        int lastIndex = _realizedLastIndex;

        if (firstIndex < 0 || lastIndex < firstIndex)
            return new Size(1500.0, 1500.0);

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            UIElement element = context.GetOrCreateElementAt(index);

            EnsureRowAnimations(element, index);

            // Базовая геометрия постоянна. Translation/Opacity дальше
            // вычисляются на compositor thread из ScrollOffset.
            element.Arrange(new Rect(0, 0, ItemWidth, ItemHeight));
        }

        return new Size(1500.0, 1500.0);
    }

    private void EnsureRowAnimations(UIElement element, int itemIndex)
    {
        if (_compositor == null || _motionProperties == null)
            InitializeComposition();

        Compositor compositor = _compositor!;
        CompositionPropertySet motionProperties = _motionProperties!;

        if (!_rowAnimations.TryGetValue(element, out RowAnimationState? state))
        {
            // Один входной расчёт расстояния и три расчёта геометрии/вида
            // вместо длинной цепочки отдельных анимаций для каждой строки.
            const double joinDistance = 280.0;
            const double continuationRadius = 1500.0;
            const double edgeFadeStart = 220.0;
            const double edgeFadeEnd = 300.0;
            const double edgeFadeStrength = 0.16;

            double joinX = Math.Sqrt(
                TrackPathRadius * TrackPathRadius -
                joinDistance * joinDistance);

            double continuationCenterX =
                joinX - continuationRadius * joinX / TrackPathRadius;

            double continuationCenterY =
                joinDistance - continuationRadius * joinDistance / TrackPathRadius;

            string continuationCenterXText =
                continuationCenterX.ToString("R", CultureInfo.InvariantCulture);

            string continuationCenterYText =
                Math.Abs(continuationCenterY).ToString("R", CultureInfo.InvariantCulture);

            string absoluteDistance = "Abs(position.Distance)";

            string continuationDistance =
                "(" + absoluteDistance + " " +
                (continuationCenterY < 0 ? "+ " : "- ") +
                continuationCenterYText + ")";

            CompositionPropertySet indexProperties =
                compositor.CreatePropertySet();

            indexProperties.InsertScalar("Index", (float)itemIndex);

            CompositionPropertySet positionProperties =
                compositor.CreatePropertySet();

            positionProperties.InsertScalar("Distance", 0.0f);

            CompositionPropertySet geometryProperties =
                compositor.CreatePropertySet();

            geometryProperties.InsertScalar("HorizontalDistance", 0.0f);
            geometryProperties.InsertScalar("VisualDistance", 0.0f);

            // Расстояние от центра строки до центра пластинки:
            // StartY + index * TrackSpacing - ScrollOffset + ItemHeight/2 - CenterY.
            double baseDistance =
                StartY + ItemHeight / 2.0 - CenterY;

            string spacingText =
                TrackSpacing.ToString("R", CultureInfo.InvariantCulture);

            string baseDistanceText =
                Math.Abs(baseDistance).ToString("R", CultureInfo.InvariantCulture);

            string distanceExpression =
                "row.Index * " + spacingText +
                " - motion.ScrollOffset " +
                (baseDistance < 0 ? "- " : "+ ") +
                baseDistanceText;

            ExpressionAnimation distanceAnimation =
                compositor.CreateExpressionAnimation(distanceExpression);

            distanceAnimation.SetReferenceParameter("row", indexProperties);
            distanceAnimation.SetReferenceParameter("motion", motionProperties);

            // X повторяет исходную дугу: окружность радиуса 362 и
            // плавное продолжение радиусом 1500 за точкой соединения 280.
            string continuationRadiusSquared =
                (continuationRadius * continuationRadius).ToString("R", CultureInfo.InvariantCulture);

            string remainingRadiusSquared =
                "(" + continuationRadiusSquared + " - " +
                continuationDistance + " * " + continuationDistance + ")";

            string horizontalDistanceExpression =
                "(" + absoluteDistance + " <= " +
                joinDistance.ToString("R", CultureInfo.InvariantCulture) +
                " ? Sqrt(Max(0.0, " +
                (TrackPathRadius * TrackPathRadius).ToString("R", CultureInfo.InvariantCulture) +
                " - " + absoluteDistance + " * " + absoluteDistance + ")) : (" +
                continuationCenterXText +
                " + Sqrt(Max(0.0, " + remainingRadiusSquared + "))))";

            ExpressionAnimation horizontalDistanceAnimation =
                compositor.CreateExpressionAnimation(horizontalDistanceExpression);

            horizontalDistanceAnimation.SetReferenceParameter(
                "position",
                positionProperties);

            // Вертикальное сжатие математически эквивалентно WPF:
            // центральный шаг 100, переход до 400, затем коэффициент 0.70.
            string compressionDelta =
                "((" + absoluteDistance + " - 100.0) / 100.0)";

            string compressedTransition =
                "(" + absoluteDistance + " - 5.0 * " +
                compressionDelta + " * " + compressionDelta + ")";

            string compressedDistance =
                "(" + absoluteDistance + " <= 400.0 ? " +
                compressedTransition + " : (0.7 * " +
                absoluteDistance + " + 75.0))";

            string visualDistanceExpression =
                "((position.Distance < 0.0 ? -1.0 : 1.0) * (" +
                absoluteDistance + " <= 100.0 ? " + absoluteDistance +
                " : " + compressedDistance + "))";

            ExpressionAnimation visualDistanceAnimation =
                compositor.CreateExpressionAnimation(visualDistanceExpression);

            visualDistanceAnimation.SetReferenceParameter(
                "position",
                positionProperties);

            // Эквивалент исходного smoothstep для основного затухания
            // и ослабления края; обе части считаются одним выражением.
            double fadeWidth = FadeEnd - FadeStart;
            double fadePolynomialCenter = FadeStart + 1.5 * fadeWidth;
            double fadePolynomialDenominator = fadeWidth * fadeWidth * fadeWidth / 2.0;

            string fadeOpacityExpression =
                "(" + absoluteDistance + " <= " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                " ? 1.0 : (" + absoluteDistance + " >= " +
                FadeEnd.ToString("R", CultureInfo.InvariantCulture) +
                " ? 0.0 : (1.0 - (" + absoluteDistance + " - " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + absoluteDistance + " - " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + fadePolynomialCenter.ToString("R", CultureInfo.InvariantCulture) +
                " - " + absoluteDistance + ") / " +
                fadePolynomialDenominator.ToString("R", CultureInfo.InvariantCulture) +
                ")))";

            double edgeFadeWidth = edgeFadeEnd - edgeFadeStart;
            double edgePolynomialCenter = edgeFadeStart + 1.5 * edgeFadeWidth;
            double edgePolynomialDenominator =
                edgeFadeWidth * edgeFadeWidth * edgeFadeWidth /
                (2.0 * edgeFadeStrength);

            string edgeOpacityExpression =
                "(" + absoluteDistance + " <= " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                " ? 1.0 : (" + absoluteDistance + " >= " +
                edgeFadeEnd.ToString("R", CultureInfo.InvariantCulture) +
                " ? " + (1.0 - edgeFadeStrength).ToString("R", CultureInfo.InvariantCulture) +
                " : (1.0 - (" + absoluteDistance + " - " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + absoluteDistance + " - " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + edgePolynomialCenter.ToString("R", CultureInfo.InvariantCulture) +
                " - " + absoluteDistance + ") / " +
                edgePolynomialDenominator.ToString("R", CultureInfo.InvariantCulture) +
                ")))";

            string opacityExpression =
                fadeOpacityExpression + " * " + edgeOpacityExpression;

            ExpressionAnimation translationAnimation =
                compositor.CreateExpressionAnimation(
                    "Vector3(670.0 + geometry.HorizontalDistance, " +
                    "702.0 + geometry.VisualDistance, 0.0)");

            translationAnimation.SetReferenceParameter(
                "geometry",
                geometryProperties);

            ExpressionAnimation opacityAnimation =
                compositor.CreateExpressionAnimation(opacityExpression);

            opacityAnimation.SetReferenceParameter(
                "position",
                positionProperties);

            translationAnimation.Target = "Translation";
            opacityAnimation.Target = "Opacity";

            // Запускаем только необходимые зависимости.
            positionProperties.StartAnimation("Distance", distanceAnimation);

            geometryProperties.StartAnimation(
                "HorizontalDistance",
                horizontalDistanceAnimation);

            geometryProperties.StartAnimation(
                "VisualDistance",
                visualDistanceAnimation);

            state = new RowAnimationState
            {
                IndexProperties = indexProperties,
                PositionProperties = positionProperties,
                GeometryProperties = geometryProperties,
                DistanceAnimation = distanceAnimation,
                HorizontalDistanceAnimation = horizontalDistanceAnimation,
                VisualDistanceAnimation = visualDistanceAnimation,
                TranslationAnimation = translationAnimation,
                OpacityAnimation = opacityAnimation,
                ItemIndex = itemIndex
            };

            _rowAnimations.Add(element, state);

            element.StartAnimation(translationAnimation);
            element.StartAnimation(opacityAnimation);
            return;
        }

        if (state.ItemIndex == itemIndex)
            return;

        state.ItemIndex = itemIndex;
        state.IndexProperties.InsertScalar("Index", (float)itemIndex);
    }

    private void GetRealizedRange(
        int itemCount,
        double verticalOffset,
        out int firstIndex,
        out int lastIndex)
    {
        ArcLayoutMath.GetRealizedRange(
            itemCount,
            StartY,
            EndY,
            CenterY,
            verticalOffset,
            ItemHeight,
            FadeEnd,
            CacheRows,
            out firstIndex,
            out lastIndex);
    }
}
