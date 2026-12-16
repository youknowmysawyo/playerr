
using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace playerr.Controls
{
    public class ArcTrackPanel : VirtualizingPanel
    {
        private const double ItemWidth = 470.0;
        private const double ItemHeight = 96.0;
        private const double ThumbnailRadius = 38.0;

        private const double FadeStart = 350.0;
        private const double FadeEnd = 500.0;

        // Дополнительный запас в одну строку за пределами затухания.
        private const double CacheRows = 1.0;

        private int _realizedFirstIndex = -1;
        private int _realizedLastIndex = -1;

        public static readonly DependencyProperty CenterXProperty =
            DependencyProperty.Register(
                nameof(CenterX),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty CenterYProperty =
            DependencyProperty.Register(
                nameof(CenterY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    750.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty RadiusProperty =
            DependencyProperty.Register(
                nameof(Radius),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    310.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty StartYProperty =
            DependencyProperty.Register(
                nameof(StartY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    402.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty EndYProperty =
            DependencyProperty.Register(
                nameof(EndY),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    1002.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnRealizationGeometryChanged));

        public static readonly DependencyProperty VerticalOffsetProperty =
            DependencyProperty.Register(
                nameof(VerticalOffset),
                typeof(double),
                typeof(ArcTrackPanel),
                new FrameworkPropertyMetadata(
                    0.0,
                    FrameworkPropertyMetadataOptions.AffectsArrange,
                    OnVerticalOffsetChanged));

        public double CenterX
        {
            get => (double)GetValue(CenterXProperty);
            set => SetValue(CenterXProperty, value);
        }

        public double CenterY
        {
            get => (double)GetValue(CenterYProperty);
            set => SetValue(CenterYProperty, value);
        }

        public double Radius
        {
            get => (double)GetValue(RadiusProperty);
            set => SetValue(RadiusProperty, value);
        }

        public double StartY
        {
            get => (double)GetValue(StartYProperty);
            set => SetValue(StartYProperty, value);
        }

        public double EndY
        {
            get => (double)GetValue(EndYProperty);
            set => SetValue(EndYProperty, value);
        }

        public double VerticalOffset
        {
            get => (double)GetValue(VerticalOffsetProperty);
            set => SetValue(VerticalOffsetProperty, value);
        }

        private static void OnRealizationGeometryChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcTrackPanel panel)
                panel.InvalidateMeasure();
        }

        private static void OnVerticalOffsetChanged(
            DependencyObject d,
            DependencyPropertyChangedEventArgs e)
        {
            if (d is ArcTrackPanel panel)
                panel.InvalidateMeasureIfRangeChanged();
        }

        private void InvalidateMeasureIfRangeChanged()
        {
            ItemsControl? owner = ItemsControl.GetItemsOwner(this);

            if (owner == null)
                return;

            GetRealizedRange(
                owner.Items.Count,
                out int firstIndex,
                out int lastIndex);

            if (firstIndex < 0 || lastIndex < firstIndex)
            {
                if (InternalChildren.Count > 0)
                    InvalidateMeasure();

                return;
            }

            // Пока новый диапазон помещается в уже созданные контейнеры,
            // достаточно обычного Arrange.
            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < 0 ||
                firstIndex < _realizedFirstIndex ||
                lastIndex > _realizedLastIndex)
            {
                InvalidateMeasure();
            }
        }

        private void GetRealizedRange(
            int itemCount,
            out int firstIndex,
            out int lastIndex)
        {
            firstIndex = -1;
            lastIndex = -1;

            if (itemCount <= 0)
                return;

            double spacing = (EndY - StartY) / 6.0;

            if (!double.IsFinite(spacing) || spacing <= 0)
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double baseDistance =
                StartY +
                ItemHeight / 2.0 -
                CenterY -
                VerticalOffset;

            if (!double.IsFinite(baseDistance))
            {
                firstIndex = 0;
                lastIndex = itemCount - 1;
                return;
            }

            double realizationDistance =
                FadeEnd + spacing * CacheRows;

            double firstCandidate =
                Math.Ceiling(
                    (-realizationDistance - baseDistance) / spacing);

            double lastCandidate =
                Math.Floor(
                    (realizationDistance - baseDistance) / spacing);

            if (lastCandidate < 0 ||
                firstCandidate > itemCount - 1)
            {
                return;
            }

            firstIndex = firstCandidate <= 0
                ? 0
                : (int)firstCandidate;

            lastIndex = lastCandidate >= itemCount - 1
                ? itemCount - 1
                : (int)lastCandidate;

            if (firstIndex > lastIndex)
            {
                firstIndex = -1;
                lastIndex = -1;
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            ItemsControl? owner = ItemsControl.GetItemsOwner(this);
            IItemContainerGenerator? generator = ItemContainerGenerator;

            if (owner == null || generator == null)
            {
                if (InternalChildren.Count > 0)
                    RemoveInternalChildRange(0, InternalChildren.Count);

                ResetRealizedRange();

                return CreatePanelSize(availableSize);
            }

            int itemCount = owner.Items.Count;

            GetRealizedRange(
                itemCount,
                out int firstIndex,
                out int lastIndex);

            // Сначала освобождаем контейнеры, которые больше
            // не нужны текущей видимой области.
            RemoveChildrenOutsideRange(
                generator,
                firstIndex,
                lastIndex);

            if (firstIndex >= 0 && lastIndex >= firstIndex)
            {
                Size childSize = new Size(
                    ItemWidth,
                    ItemHeight);

                GeneratorPosition startPosition =
                    generator.GeneratorPositionFromIndex(firstIndex);

                int childIndex =
                    startPosition.Offset == 0
                        ? startPosition.Index
                        : startPosition.Index + 1;

                using (generator.StartAt(
                    startPosition,
                    GeneratorDirection.Forward,
                    true))
                {
                    for (int itemIndex = firstIndex;
                         itemIndex <= lastIndex;
                         itemIndex++)
                    {
                        bool newlyRealized;

                        UIElement? child =
                            generator.GenerateNext(
                                out newlyRealized) as UIElement;

                        if (child == null)
                            break;

                        EnsureChildAtIndex(
                            generator,
                            child,
                            ref childIndex,
                            newlyRealized);

                        child.Measure(childSize);

                        childIndex++;
                    }
                }
            }

            UpdateRealizedRange(generator);

            return CreatePanelSize(availableSize);
        }

        private void EnsureChildAtIndex(
            IItemContainerGenerator generator,
            UIElement child,
            ref int childIndex,
            bool newlyRealized)
        {
            int existingIndex =
                InternalChildren.IndexOf(child);

            // Контейнер уже находится на правильном месте.
            // Это обычная ситуация для ранее реализованного элемента.
            if (existingIndex == childIndex)
            {
                if (newlyRealized)
                    generator.PrepareItemContainer(child);

                return;
            }

            // Контейнер мог быть возвращён генератором из очереди
            // повторного использования либо находиться в другом месте.
            if (existingIndex >= 0)
            {
                RemoveInternalChildRange(existingIndex, 1);

                if (existingIndex < childIndex)
                    childIndex--;
            }

            int insertionIndex = Math.Max(
                0,
                Math.Min(childIndex, InternalChildren.Count));

            if (insertionIndex >= InternalChildren.Count)
                AddInternalChild(child);
            else
                InsertInternalChild(insertionIndex, child);

            // Подготавливаем как новый, так и повторно использованный
            // контейнер после его добавления в визуальное дерево.
            generator.PrepareItemContainer(child);
        }

        private void RemoveChildrenOutsideRange(
            IItemContainerGenerator generator,
            int firstIndex,
            int lastIndex)
        {
            IRecyclingItemContainerGenerator? recyclingGenerator =
                generator as IRecyclingItemContainerGenerator;

            // Удаляем с конца, чтобы индексы оставшихся контейнеров
            // при последовательной очистке не смещались.
            for (int childIndex = InternalChildren.Count - 1;
                 childIndex >= 0;
                 childIndex--)
            {
                var position =
                    new GeneratorPosition(childIndex, 0);

                int itemIndex =
                    generator.IndexFromGeneratorPosition(position);

                if (itemIndex >= firstIndex &&
                    itemIndex <= lastIndex)
                {
                    continue;
                }

                // Если генератор уже не связывает этот элемент
                // с индексом, удаляем только визуальный контейнер.
                if (itemIndex < 0)
                {
                    RemoveInternalChildRange(childIndex, 1);
                    continue;
                }

                if (recyclingGenerator != null)
                {
                    // Сначала сообщаем генератору о переработке.
                    recyclingGenerator.Recycle(position, 1);

                    // Затем отсоединяем контейнер от панели.
                    RemoveInternalChildRange(childIndex, 1);
                }
                else
                {
                    RemoveInternalChildRange(childIndex, 1);

                    generator.Remove(position, 1);
                }
            }
        }

        private void UpdateRealizedRange(
            IItemContainerGenerator generator)
        {
            int count = InternalChildren.Count;

            if (count == 0)
            {
                ResetRealizedRange();
                return;
            }

            _realizedFirstIndex =
                generator.IndexFromGeneratorPosition(
                    new GeneratorPosition(0, 0));

            _realizedLastIndex =
                generator.IndexFromGeneratorPosition(
                    new GeneratorPosition(count - 1, 0));

            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < _realizedFirstIndex)
            {
                ResetRealizedRange();
            }
        }

        private void ResetRealizedRange()
        {
            _realizedFirstIndex = -1;
            _realizedLastIndex = -1;
        }

        private static Size CreatePanelSize(Size availableSize)
        {
            return new Size(
                double.IsInfinity(availableSize.Width)
                    ? 1500
                    : availableSize.Width,

                double.IsInfinity(availableSize.Height)
                    ? 1500
                    : availableSize.Height);
        }

        private static double CalculateHorizontalDistance(
            double absoluteDistance,
            double pathRadius)
        {
            const double joinDistance = 280.0;
            const double continuationRadius = 1500.0;

            if (absoluteDistance <= joinDistance)
            {
                return Math.Sqrt(
                    Math.Max(
                        0,
                        pathRadius * pathRadius -
                        absoluteDistance * absoluteDistance));
            }

            double joinX = Math.Sqrt(
                Math.Max(
                    0,
                    pathRadius * pathRadius -
                    joinDistance * joinDistance));

            double continuationCenterX =
                joinX -
                continuationRadius * joinX / pathRadius;

            double continuationCenterY =
                joinDistance -
                continuationRadius * joinDistance / pathRadius;

            double distanceFromContinuationCenter =
                absoluteDistance - continuationCenterY;

            double remainingRadiusSquared =
                continuationRadius * continuationRadius -
                distanceFromContinuationCenter *
                distanceFromContinuationCenter;

            if (remainingRadiusSquared <= 0)
                return continuationCenterX;

            return continuationCenterX +
                Math.Sqrt(remainingRadiusSquared);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            int count = InternalChildren.Count;

            if (count == 0)
                return finalSize;

            IItemContainerGenerator? generator = ItemContainerGenerator;

            if (generator == null)
                return finalSize;

            const double pathRadiusAddition = 14.0;

            double spacing = (EndY - StartY) / 6.0;

            double pathRadius =
                Radius +
                ThumbnailRadius +
                pathRadiusAddition;

            for (int i = 0; i < count; i++)
            {
                UIElement child = InternalChildren[i];

                int itemIndex =
                    generator.IndexFromGeneratorPosition(
                        new GeneratorPosition(i, 0));

                if (itemIndex < 0)
                {
                    child.Opacity = 0;
                    child.Arrange(new Rect(0, 0, 0, 0));
                    continue;
                }

                double rowCenterY =
                    StartY +
                    itemIndex * spacing -
                    VerticalOffset +
                    ItemHeight / 2.0;

                double distanceY =
                    rowCenterY - CenterY;

                double absoluteDistance =
                    Math.Abs(distanceY);

                double horizontalDistance =
                    CalculateHorizontalDistance(
                        absoluteDistance,
                        pathRadius);

                double x =
                    CenterX +
                    horizontalDistance -
                    ThumbnailRadius -
                    42.0;

                double y =
                    rowCenterY -
                    ItemHeight / 2.0;

                double opacity = 1.0;

                if (absoluteDistance > FadeStart)
                {
                    double progress =
                        (absoluteDistance - FadeStart) /
                        (FadeEnd - FadeStart);

                    progress = Math.Max(
                        0,
                        Math.Min(1, progress));

                    double smoothProgress =
                        progress * progress *
                        (3.0 - 2.0 * progress);

                    opacity = 1.0 - smoothProgress;
                }

                if (absoluteDistance >= FadeEnd)
                    opacity = 0;

                // Дополнительное затемнение крайних строк.
                double edgeProgress =
                    (absoluteDistance - 220.0) / 80.0;

                edgeProgress =
                    Math.Max(0, Math.Min(1, edgeProgress));

                double edgeSmooth =
                    edgeProgress * edgeProgress *
                    (3.0 - 2.0 * edgeProgress);

                double edgeOpacity =
                    1.0 - 0.16 * edgeSmooth;

                opacity *= edgeOpacity;

                child.Opacity = opacity;

                child.Arrange(
                    new Rect(
                        x,
                        y,
                        ItemWidth,
                        ItemHeight));
            }

            return finalSize;
        }

        protected override void OnItemsChanged(
            object sender,
            ItemsChangedEventArgs args)
        {
            base.OnItemsChanged(sender, args);

            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Reset:

                    // При Reset ItemContainerGenerator уже сбросил
                    // свои связи через RemoveAll.
                    // Поэтому старые контейнеры здесь только
                    // отсоединяются от визуального дерева.
                    if (InternalChildren.Count > 0)
                    {
                        RemoveInternalChildRange(
                            0,
                            InternalChildren.Count);
                    }

                    ResetRealizedRange();
                    break;

                case NotifyCollectionChangedAction.Remove:

                    RemoveChildRange(
                        args.Position,
                        args.ItemUICount);

                    ResetRealizedRange();
                    break;

                case NotifyCollectionChangedAction.Move:

                    RemoveChildRange(
                        args.OldPosition,
                        args.ItemUICount);

                    ResetRealizedRange();
                    break;

                case NotifyCollectionChangedAction.Replace:

                    ReplaceRealizedChildren(args);

                    ResetRealizedRange();
                    break;

                default:

                    ResetRealizedRange();
                    break;
            }

            InvalidateMeasure();
        }

        private void RemoveChildRange(
            GeneratorPosition position,
            int itemUICount)
        {
            if (itemUICount <= 0)
                return;

            int childIndex = position.Index;

            if (position.Offset > 0)
                childIndex++;

            if (childIndex < 0 ||
                childIndex >= InternalChildren.Count)
            {
                return;
            }

            int removeCount = Math.Min(
                itemUICount,
                InternalChildren.Count - childIndex);

            if (removeCount > 0)
            {
                RemoveInternalChildRange(
                    childIndex,
                    removeCount);
            }
        }

        private void ReplaceRealizedChildren(
            ItemsChangedEventArgs args)
        {
            if (args.ItemUICount <= 0)
                return;

            IItemContainerGenerator? generator =
                ItemContainerGenerator;

            if (generator == null)
                return;

            int childIndex = args.Position.Index;

            if (args.Position.Offset > 0)
                childIndex++;

            using (generator.StartAt(
                args.Position,
                GeneratorDirection.Forward,
                true))
            {
                for (int i = 0; i < args.ItemUICount; i++)
                {
                    bool newlyRealized;

                    UIElement? child =
                        generator.GenerateNext(
                            out newlyRealized) as UIElement;

                    if (child == null)
                        break;

                    int existingIndex =
                        InternalChildren.IndexOf(child);

                    if (existingIndex != childIndex)
                    {
                        if (existingIndex >= 0)
                        {
                            RemoveInternalChildRange(
                                existingIndex,
                                1);

                            if (existingIndex < childIndex)
                                childIndex--;
                        }

                        int insertionIndex = Math.Max(
                            0,
                            Math.Min(
                                childIndex,
                                InternalChildren.Count));

                        if (insertionIndex >= InternalChildren.Count)
                            AddInternalChild(child);
                        else
                            InsertInternalChild(
                                insertionIndex,
                                child);
                    }

                    generator.PrepareItemContainer(child);

                    childIndex++;
                }
            }
        }

        protected override void OnClearChildren()
        {
            base.OnClearChildren();

            ResetRealizedRange();
        }
    }
}
