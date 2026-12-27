using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI.Layouts;

/// <summary>
/// Виртуализированная дуговая раскладка.
/// Контейнеры размещаются один раз в локальной точке (0, 0).
/// Их перемещение и прозрачность обновляются на Composition thread.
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

    private const float TrackSpacing = 100.0f;

    private sealed class RowAnimationState
    {
        public required CompositionPropertySet PositionProperties { get; init; }
        public required CompositionPropertySet GeometryProperties { get; init; }
        public int ItemIndex { get; set; }
    }

    private readonly ConditionalWeakTable<UIElement, RowAnimationState>
        _rowAnimations = new();

    private double _verticalOffset;
    private int _realizedItemCount;
    private int _realizedFirstIndex = -1;
    private int _realizedLastIndex = -1;

    private Compositor? _compositor;
    private CompositionPropertySet? _motionProperties;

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

            // При обычной прокрутке layout не инвалидируется.
            // Measure нужен только когда в видимую область должны войти
            // строки за пределами текущего виртуализированного диапазона.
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

            EnsureRowAnimation(element, index);

            // Layout-координаты стабильны. Вся дуговая геометрия находится
            // в Composition Translation и не вызывает повторный Arrange.
            element.Arrange(
                new Rect(
                    0.0,
                    0.0,
                    ItemWidth,
                    ItemHeight));
        }

        return new Size(1500.0, 1500.0);
    }

    private void EnsureRowAnimation(
        UIElement element,
        int itemIndex)
    {
        if (_compositor == null || _motionProperties == null)
            InitializeComposition();

        if (_rowAnimations.TryGetValue(
            element,
            out RowAnimationState? existingState))
        {
            if (existingState.ItemIndex != itemIndex)
            {
                // ItemsRepeater может повторно использовать тот же контейнер.
                // Обновляем значение в PropertySet: изменение параметра уже
                // запущенной ExpressionAnimation само по себе не обновляет
                // выполняющееся выражение.
                existingState.PositionProperties.InsertScalar(
                    "ItemIndex",
                    itemIndex);

                existingState.ItemIndex = itemIndex;
            }

            return;
        }

        Compositor compositor = _compositor!;
        CompositionPropertySet motionProperties = _motionProperties!;

        CompositionPropertySet positionProperties =
            compositor.CreatePropertySet();

        positionProperties.InsertScalar("ItemIndex", itemIndex);
        positionProperties.InsertScalar("Distance", 0.0f);
        positionProperties.InsertScalar("FadeOpacity", 1.0f);
        positionProperties.InsertScalar("EdgeOpacity", 1.0f);

        CompositionPropertySet geometryProperties =
            compositor.CreatePropertySet();

        geometryProperties.InsertScalar("HorizontalDistance", 0.0f);
        geometryProperties.InsertScalar("VisualDistance", 0.0f);

        // distanceY = StartY + ItemHeight / 2 - CenterY
        //             + itemIndex * 100 - ScrollOffset.
        ExpressionAnimation distance =
            compositor.CreateExpressionAnimation(
                "position.ItemIndex*100.0-motion.ScrollOffset-300.0");

        distance.SetReferenceParameter("position", positionProperties);
        distance.SetReferenceParameter("motion", motionProperties);

        positionProperties.StartAnimation("Distance", distance);

        // Точная исходная окружность радиуса 362; после 280 px —
        // продолжение кривой радиусом 1500 px.
        const string horizontalDistanceExpression =
            "(Abs(position.Distance)<=280.0?Sqrt(Max(0.0,131044.0-position.Distance*position.Distance)):(-721.2870447229722+Sqrt(Max(0.0,2250000.0-(Abs(position.Distance)+880.220994475138)*(Abs(position.Distance)+880.220994475138)))))";

        ExpressionAnimation horizontalDistance =
            compositor.CreateExpressionAnimation(
                horizontalDistanceExpression);

        horizontalDistance.SetReferenceParameter(
            "position",
            positionProperties);

        geometryProperties.StartAnimation(
            "HorizontalDistance",
            horizontalDistance);

        // Повторяет CompressOuterVerticalDistance из ArcLayoutMath.
        const string visualDistanceExpression =
            "(Abs(position.Distance)<=100.0?position.Distance:(position.Distance<0.0?-1.0:1.0)*(1.1*Min(Abs(position.Distance),400.0)-5.0-0.0005*Min(Abs(position.Distance),400.0)*Min(Abs(position.Distance),400.0)+Max(0.0,0.7*(Abs(position.Distance)-400.0))))";

        ExpressionAnimation visualDistance =
            compositor.CreateExpressionAnimation(
                visualDistanceExpression);

        visualDistance.SetReferenceParameter(
            "position",
            positionProperties);

        geometryProperties.StartAnimation(
            "VisualDistance",
            visualDistance);

        // SmoothStep на интервале FadeStart..FadeEnd.
        const string fadeOpacityExpression =
            "(Abs(position.Distance)<=350.0?1.0:(Abs(position.Distance)>=500.0?0.0:1.0-(Abs(position.Distance)-350.0)*(Abs(position.Distance)-350.0)*(575.0-Abs(position.Distance))/1687500.0))";

        ExpressionAnimation fadeOpacity =
            compositor.CreateExpressionAnimation(
                fadeOpacityExpression);

        fadeOpacity.SetReferenceParameter(
            "position",
            positionProperties);

        positionProperties.StartAnimation(
            "FadeOpacity",
            fadeOpacity);

        const string edgeOpacityExpression =
            "(Abs(position.Distance)<=220.0?1.0:(Abs(position.Distance)>=300.0?0.84:1.0-(Abs(position.Distance)-220.0)*(Abs(position.Distance)-220.0)*(340.0-Abs(position.Distance))/1600000.0))";

        ExpressionAnimation edgeOpacity =
            compositor.CreateExpressionAnimation(
                edgeOpacityExpression);

        edgeOpacity.SetReferenceParameter(
            "position",
            positionProperties);

        positionProperties.StartAnimation(
            "EdgeOpacity",
            edgeOpacity);

        Visual visual = ElementCompositionPreview.GetElementVisual(element);

        ExpressionAnimation translation =
            compositor.CreateExpressionAnimation(
                "Vector3(670.0+geometry.HorizontalDistance,702.0+geometry.VisualDistance,0.0)");

        translation.SetReferenceParameter(
            "geometry",
            geometryProperties);

        // Указываем целевые Composition-свойства явно.
        visual.StartAnimation("Translation", translation);

        ExpressionAnimation opacity =
            compositor.CreateExpressionAnimation(
                "position.FadeOpacity*position.EdgeOpacity");

        opacity.SetReferenceParameter(
            "position",
            positionProperties);

        visual.StartAnimation("Opacity", opacity);

        _rowAnimations.Add(
            element,
            new RowAnimationState
            {
                PositionProperties = positionProperties,
                GeometryProperties = geometryProperties,
                ItemIndex = itemIndex
            });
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
