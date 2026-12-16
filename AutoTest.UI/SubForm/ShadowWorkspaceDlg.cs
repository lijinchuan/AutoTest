using AutoTest.Data;
using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace AutoTest.UI.SubForm
{
    /// <summary>
    /// 影子目录设置：开关、根目录、立即重建。
    ///
    /// 影子目录是给 AI 看的只读镜像：按左侧树导出用例/脚本/环境/测试包，
    /// 软件里（含 HTTP 接口）每次保存/删除都会增量同步过去。
    /// 全部代码构建，无 Designer/resx。
    /// </summary>
    public class ShadowWorkspaceDlg : SubBaseDlg
    {
        private readonly CheckBox _chkEnabled;
        private readonly TextBox _txtRoot;
        private readonly Button _btnBrowse;
        private readonly Button _btnSave;
        private readonly Button _btnRebuild;
        private readonly Button _btnCancel;
        private readonly Label _lblStatus;

        public ShadowWorkspaceDlg()
        {
            this.Text = "影子目录";
            this.StartPosition = FormStartPosition.CenterParent;
            this.ClientSize = new Size(680, 250);
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;

            var lblTip = new Label
            {
                Text = "影子目录把左侧树、用例和脚本镜像成磁盘文件，供 AI 直接读取。"
                     + "\r\nAI 不直接改文件，而是按文件里的 ID 调用接口；接口保存后影子目录会自动更新。",
                Location = new Point(12, 10),
                Size = new Size(656, 40),
                ForeColor = Color.DimGray
            };

            _chkEnabled = new CheckBox
            {
                Text = "启用影子目录（保存、删除、重命名都会自动同步）",
                Location = new Point(12, 58),
                Size = new Size(400, 24)
            };

            var lblRoot = new Label
            {
                Text = "根目录：",
                Location = new Point(12, 96),
                Size = new Size(60, 24),
                TextAlign = ContentAlignment.MiddleLeft
            };

            _txtRoot = new TextBox
            {
                Location = new Point(78, 94),
                Size = new Size(494, 24)
            };

            _btnBrowse = new Button
            {
                Text = "浏览...",
                Location = new Point(580, 92),
                Size = new Size(88, 28)
            };
            _btnBrowse.Click += BtnBrowse_Click;

            _lblStatus = new Label
            {
                Text = string.Empty,
                Location = new Point(12, 130),
                Size = new Size(656, 40),
                ForeColor = Color.DimGray
            };

            _btnSave = new Button
            {
                Text = "保存并重建",
                Location = new Point(314, 196),
                Size = new Size(110, 32)
            };
            _btnSave.Click += BtnSave_Click;

            _btnRebuild = new Button
            {
                Text = "立即重建",
                Location = new Point(430, 196),
                Size = new Size(106, 32)
            };
            _btnRebuild.Click += BtnRebuild_Click;

            _btnCancel = new Button
            {
                Text = "取消",
                Location = new Point(562, 196),
                Size = new Size(106, 32),
                DialogResult = DialogResult.Cancel
            };

            this.Controls.Add(lblTip);
            this.Controls.Add(_chkEnabled);
            this.Controls.Add(lblRoot);
            this.Controls.Add(_txtRoot);
            this.Controls.Add(_btnBrowse);
            this.Controls.Add(_lblStatus);
            this.Controls.Add(_btnSave);
            this.Controls.Add(_btnRebuild);
            this.Controls.Add(_btnCancel);

            this.AcceptButton = _btnSave;
            this.CancelButton = _btnCancel;

            this.Load += ShadowWorkspaceDlg_Load;
        }

        private void ShadowWorkspaceDlg_Load(object sender, EventArgs e)
        {
            _chkEnabled.Checked = ShadowWorkspace.Enabled;
            _txtRoot.Text = ShadowWorkspace.Root;
            if (string.IsNullOrWhiteSpace(_txtRoot.Text))
            {
                _txtRoot.Text = DefaultRoot();
            }

            RefreshStatus();
        }

        private static string DefaultRoot()
        {
            try
            {
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                return Path.Combine(documents, "AutoTest影子目录");
            }
            catch
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "shadow-workspace");
            }
        }

        private void RefreshStatus()
        {
            _lblStatus.Text = ShadowWorkspace.GetStatusText()
                + "\r\n目录里的文件可以随时删掉重建；手工改文件会在下次同步时被覆盖。";
        }

        private void BtnBrowse_Click(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择影子目录（建议选一个空目录）";
                dlg.ShowNewFolderButton = true;
                if (!string.IsNullOrWhiteSpace(_txtRoot.Text) && Directory.Exists(_txtRoot.Text))
                {
                    dlg.SelectedPath = _txtRoot.Text;
                }

                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _txtRoot.Text = dlg.SelectedPath;
                }
            }
        }

        private void BtnSave_Click(object sender, EventArgs e)
        {
            var root = _txtRoot.Text.Trim();
            var enabled = _chkEnabled.Checked;

            if (enabled && string.IsNullOrWhiteSpace(root))
            {
                MessageBox.Show(this, "启用影子目录时必须选择根目录。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var oldRoot = ShadowWorkspace.Root;
            var oldEnabled = ShadowWorkspace.Enabled;

            try
            {
                this.Cursor = Cursors.WaitCursor;
                ShadowWorkspace.Configure(root, enabled);
                if (enabled)
                {
                    ShadowWorkspace.Rebuild();
                }

                RefreshStatus();
                this.DialogResult = DialogResult.OK;
                this.Close();
            }
            catch (Exception ex)
            {
                // 重建失败就把配置回滚，避免程序一直指着不可用的目录
                try
                {
                    ShadowWorkspace.Configure(oldRoot, oldEnabled);
                }
                catch
                {
                }

                MessageBox.Show(this, "影子目录保存失败：\r\n" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                this.Cursor = Cursors.Default;
            }
        }

        private void BtnRebuild_Click(object sender, EventArgs e)
        {
            var root = _txtRoot.Text.Trim();
            if (string.IsNullOrWhiteSpace(root))
            {
                MessageBox.Show(this, "请先选择根目录。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!_chkEnabled.Checked)
            {
                MessageBox.Show(this, "请先勾选“启用影子目录”。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var oldRoot = ShadowWorkspace.Root;
            var oldEnabled = ShadowWorkspace.Enabled;
            try
            {
                this.Cursor = Cursors.WaitCursor;
                ShadowWorkspace.Configure(root, true);
                ShadowWorkspace.Rebuild();
                RefreshStatus();
                MessageBox.Show(this, "影子目录已重建。", "完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                try
                {
                    ShadowWorkspace.Configure(oldRoot, oldEnabled);
                }
                catch
                {
                }

                MessageBox.Show(this, "影子目录重建失败：\r\n" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                this.Cursor = Cursors.Default;
            }
        }
    }
}
