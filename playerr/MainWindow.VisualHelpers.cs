
using playerr.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace playerr
{
    public partial class MainWindow
    {
        // ------------------------------------------------------------
        // ПОИСК ВИЗУАЛЬНЫХ ЭЛЕМЕНТОВ
        // ------------------------------------------------------------

        private static T? FindVisualChild<T>(
            DependencyObject parent)
            where T : DependencyObject
        {
            int count =
                VisualTreeHelper.GetChildrenCount(parent);

            for (int i = 0; i < count; i++)
            {
                DependencyObject child =
                    VisualTreeHelper.GetChild(parent, i);

                if (child is T result)
                    return result;

                T? nested =
                    FindVisualChild<T>(child);

                if (nested != null)
                    return nested;
            }

            return null;
        }
    }
}
