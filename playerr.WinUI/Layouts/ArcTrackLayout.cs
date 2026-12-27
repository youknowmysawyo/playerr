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
        public required CompositionPropertySet AbsoluteDistanceProperties { get; init; }
        public required CompositionPropertySet ShapeProperties { get; init; }
        public required CompositionPropertySet OpacityPartsProperties { get; init; }
        public required CompositionPropertySet GeometryProperties { get; init; }

        public required ExpressionAnimation DistanceAnimation { get; init; }
        public required ExpressionAnimation AbsoluteDistanceAnimation { get; init; }
        public required ExpressionAnimation CompressedDistanceAnimation { get; init; }
        public required ExpressionAnimation RemainingRadiusSquaredAnimation { get; init; }
        public required ExpressionAnimation HorizontalDistanceAnimation { get; init; }
        public required ExpressionAnimation VisualDistanceAnimation { get; init; }
        public required ExpressionAnimation FadeOpacityAnimation { get; init; }
        public required ExpressionAnimation EdgeOpacityAnimation { get; init; }
        public required ExpressionAnimation RowOpacityAnimation { get; init; }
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
            // Разделяем расчёт на короткие выражения, чтобы каждая формула
            // укладывалась в ограничение ExpressionAnimation по длине строки.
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

            string continuationDistance =
                "(row.AbsoluteDistance " +
                (continuationCenterY < 0 ? "+ " : "- ") +
                continuationCenterYText + ")";

            string continuationRadiusSquared =
                (continuationRadius * continuationRadius).ToString("R", CultureInfo.InvariantCulture);

            CompositionPropertySet indexProperties =
                compositor.CreatePropertySet();

            indexProperties.InsertScalar("Index", (float)itemIndex);

            CompositionPropertySet positionProperties =
                compositor.CreatePropertySet();

            positionProperties.InsertScalar("Distance", 0.0f);

            CompositionPropertySet absoluteDistanceProperties =
                compositor.CreatePropertySet();

            absoluteDistanceProperties.InsertScalar("AbsoluteDistance", 0.0f);

            CompositionPropertySet shapeProperties =
                compositor.CreatePropertySet();

            shapeProperties.InsertScalar("CompressedDistance", 0.0f);
            shapeProperties.InsertScalar("RemainingRadiusSquared", 0.0f);

            CompositionPropertySet opacityPartsProperties =
                compositor.CreatePropertySet();

            opacityPartsProperties.InsertScalar("FadeOpacity", 1.0f);
            opacityPartsProperties.InsertScalar("EdgeOpacity", 1.0f);

            CompositionPropertySet geometryProperties =
                compositor.CreatePropertySet();

            geometryProperties.InsertScalar("HorizontalDistance", 0.0f);
            geometryProperties.InsertScalar("VisualDistance", 0.0f);
            geometryProperties.InsertScalar("Opacity", 1.0f);

            // StartY + index * TrackSpacing - ScrollOffset + ItemHeight / 2 - CenterY.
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

            ExpressionAnimation absoluteDistanceAnimation =
                compositor.CreateExpressionAnimation("Abs(position.Distance)");

            absoluteDistanceAnimation.SetReferenceParameter(
                "position",
                positionProperties);

            // Сжатие эквивалентно исходной формуле WPF:
            // до 4 шагов — квадратичный переход, дальше расстояние растёт с коэффициентом 0.70.
            double compressionQuadraticFactor =
                0.5 * ((1.0 - 0.70) / 3.0) * TrackSpacing;

            double compressionTransitionEnd =
                4.0 * TrackSpacing;

            double compressionContinuationOffset =
                0.75 * TrackSpacing;

            string normalizedDistance =
                "(row.AbsoluteDistance / " + spacingText + ")";

            string compressionDelta =
                "(" + normalizedDistance + " - 1.0)";

            string compressedDistanceExpression =
                "(row.AbsoluteDistance <= " +
                compressionTransitionEnd.ToString("R", CultureInfo.InvariantCulture) +
                " ? (row.AbsoluteDistance - " +
                compressionQuadraticFactor.ToString("R", CultureInfo.InvariantCulture) +
                " * " + compressionDelta + " * " + compressionDelta +
                ") : (0.7 * row.AbsoluteDistance + " +
                compressionContinuationOffset.ToString("R", CultureInfo.InvariantCulture) +
                "))";

            ExpressionAnimation compressedDistanceAnimation =
                compositor.CreateExpressionAnimation(compressedDistanceExpression);

            compressedDistanceAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            string remainingRadiusSquaredExpression =
                continuationRadiusSquared + " - " +
                continuationDistance + " * " + continuationDistance;

            ExpressionAnimation remainingRadiusSquaredAnimation =
                compositor.CreateExpressionAnimation(remainingRadiusSquaredExpression);

            remainingRadiusSquaredAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            string pathRadiusSquared =
                (TrackPathRadius * TrackPathRadius).ToString("R", CultureInfo.InvariantCulture);

            string horizontalDistanceExpression =
                "(row.AbsoluteDistance <= " +
                joinDistance.ToString("R", CultureInfo.InvariantCulture) +
                " ? Sqrt(Max(0.0, " + pathRadiusSquared +
                " - row.AbsoluteDistance * row.AbsoluteDistance)) : (" +
                continuationCenterXText +
                " + Sqrt(Max(0.0, shape.RemainingRadiusSquared))))";

            ExpressionAnimation horizontalDistanceAnimation =
                compositor.CreateExpressionAnimation(horizontalDistanceExpression);

            horizontalDistanceAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            horizontalDistanceAnimation.SetReferenceParameter(
                "shape",
                shapeProperties);

            string visualDistanceExpression =
                "(row.AbsoluteDistance <= " + spacingText +
                " ? position.Distance : " +
                "(position.Distance < 0.0 ? -shape.CompressedDistance : " +
                "shape.CompressedDistance))";

            ExpressionAnimation visualDistanceAnimation =
                compositor.CreateExpressionAnimation(visualDistanceExpression);

            visualDistanceAnimation.SetReferenceParameter(
                "position",
                positionProperties);

            visualDistanceAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            visualDistanceAnimation.SetReferenceParameter(
                "shape",
                shapeProperties);

            // Исходный smoothstep записан полиномом, чтобы не дублировать
            // длинное Clamp-выражение внутри одной строки формулы.
            double fadeWidth = FadeEnd - FadeStart;
            double fadePolynomialCenter = FadeStart + 1.5 * fadeWidth;
            double fadePolynomialDenominator = fadeWidth * fadeWidth * fadeWidth / 2.0;

            string fadeOpacityExpression =
                "(row.AbsoluteDistance <= " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                " ? 1.0 : (row.AbsoluteDistance >= " +
                FadeEnd.ToString("R", CultureInfo.InvariantCulture) +
                " ? 0.0 : (1.0 - (row.AbsoluteDistance - " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (row.AbsoluteDistance - " +
                FadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + fadePolynomialCenter.ToString("R", CultureInfo.InvariantCulture) +
                " - row.AbsoluteDistance) / " +
                fadePolynomialDenominator.ToString("R", CultureInfo.InvariantCulture) +
                ")))";

            ExpressionAnimation fadeOpacityAnimation =
                compositor.CreateExpressionAnimation(fadeOpacityExpression);

            fadeOpacityAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            double edgeFadeWidth = edgeFadeEnd - edgeFadeStart;
            double edgePolynomialCenter = edgeFadeStart + 1.5 * edgeFadeWidth;
            double edgePolynomialDenominator =
                edgeFadeWidth * edgeFadeWidth * edgeFadeWidth /
                (2.0 * edgeFadeStrength);

            string edgeOpacityExpression =
                "(row.AbsoluteDistance <= " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                " ? 1.0 : (row.AbsoluteDistance >= " +
                edgeFadeEnd.ToString("R", CultureInfo.InvariantCulture) +
                " ? " + (1.0 - edgeFadeStrength).ToString("R", CultureInfo.InvariantCulture) +
                " : (1.0 - (row.AbsoluteDistance - " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (row.AbsoluteDistance - " +
                edgeFadeStart.ToString("R", CultureInfo.InvariantCulture) +
                ") * (" + edgePolynomialCenter.ToString("R", CultureInfo.InvariantCulture) +
                " - row.AbsoluteDistance) / " +
                edgePolynomialDenominator.ToString("R", CultureInfo.InvariantCulture) +
                ")))";

            ExpressionAnimation edgeOpacityAnimation =
                compositor.CreateExpressionAnimation(edgeOpacityExpression);

            edgeOpacityAnimation.SetReferenceParameter(
                "row",
                absoluteDistanceProperties);

            ExpressionAnimation rowOpacityAnimation =
                compositor.CreateExpressionAnimation(
                    "parts.FadeOpacity * parts.EdgeOpacity");

            rowOpacityAnimation.SetReferenceParameter(
                "parts",
                opacityPartsProperties);

            // Финальные выражения только собирают готовые координаты.
            ExpressionAnimation translationAnimation =
                compositor.CreateExpressionAnimation(
                    "Vector3(750.0 + geometry.HorizontalDistance - 38.0 - 42.0, " +
                    "750.0 + geometry.VisualDistance - 48.0, 0.0)");

            translationAnimation.SetReferenceParameter(
                "geometry",
                geometryProperties);

            translationAnimation.Target = "Translation";

            ExpressionAnimation opacityAnimation =
                compositor.CreateExpressionAnimation("geometry.Opacity");

            opacityAnimation.SetReferenceParameter(
                "geometry",
                geometryProperties);

            opacityAnimation.Target = "Opacity";

            // Запускаем зависимости от исходного значения к итоговым координатам.
            positionProperties.StartAnimation("Distance", distanceAnimation);

            absoluteDistanceProperties.StartAnimation(
                "AbsoluteDistance",
                absoluteDistanceAnimation);

            shapeProperties.StartAnimation(
                "CompressedDistance",
                compressedDistanceAnimation);

            shapeProperties.StartAnimation(
                "RemainingRadiusSquared",
                remainingRadiusSquaredAnimation);

            opacityPartsProperties.StartAnimation(
                "FadeOpacity",
                fadeOpacityAnimation);

            opacityPartsProperties.StartAnimation(
                "EdgeOpacity",
                edgeOpacityAnimation);

            geometryProperties.StartAnimation(
                "HorizontalDistance",
                horizontalDistanceAnimation);

            geometryProperties.StartAnimation(
                "VisualDistance",
                visualDistanceAnimation);

            geometryProperties.StartAnimation(
                "Opacity",
                rowOpacityAnimation);

            state = new RowAnimationState
            {
                IndexProperties = indexProperties,
                PositionProperties = positionProperties,
                AbsoluteDistanceProperties = absoluteDistanceProperties,
                ShapeProperties = shapeProperties,
                OpacityPartsProperties = opacityPartsProperties,
                GeometryProperties = geometryProperties,
                DistanceAnimation = distanceAnimation,
                AbsoluteDistanceAnimation = absoluteDistanceAnimation,
                CompressedDistanceAnimation = compressedDistanceAnimation,
                RemainingRadiusSquaredAnimation = remainingRadiusSquaredAnimation,
                HorizontalDistanceAnimation = horizontalDistanceAnimation,
                VisualDistanceAnimation = visualDistanceAnimation,
                FadeOpacityAnimation = fadeOpacityAnimation,
                EdgeOpacityAnimation = edgeOpacityAnimation,
                RowOpacityAnimation = rowOpacityAnimation,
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
