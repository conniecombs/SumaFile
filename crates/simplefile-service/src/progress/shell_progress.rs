//! Collect per-item Shell results for the benchmark. PerformOperations can succeed after an item fails.
use std::sync::{Arc, Mutex};
use windows::core::{implement, Result, HRESULT, PCWSTR};
use windows::Win32::UI::Shell::{
    IFileOperationProgressSink, IFileOperationProgressSink_Impl, IShellItem,
};

#[derive(Clone, Default)]
pub(super) struct Outcomes(Arc<Mutex<Status>>);

#[derive(Default)]
struct Status {
    items: usize,
    failure: Option<HRESULT>,
}

impl Outcomes {
    fn record(&self, hr: HRESULT, item: bool) {
        let mut status = self.0.lock().unwrap_or_else(|e| e.into_inner());
        status.items += usize::from(item);
        if hr.is_err() && status.failure.is_none() {
            status.failure = Some(hr);
        }
    }

    pub(super) fn check(&self) -> Result<()> {
        let status = self.0.lock().unwrap_or_else(|e| e.into_inner());
        println!("SUMAFILE_SHELL_ITEMS {}", status.items);
        if let Some(hr) = status.failure {
            return hr.ok();
        }
        if status.items == 0 {
            return Err(windows::core::Error::from_hresult(
                windows::Win32::Foundation::E_UNEXPECTED,
            ));
        }
        Ok(())
    }
}

#[implement(IFileOperationProgressSink)]
pub(super) struct Sink(pub(super) Outcomes);

#[allow(non_snake_case)]
impl IFileOperationProgressSink_Impl for Sink {
    fn StartOperations(&self) -> Result<()> {
        Ok(())
    }
    fn FinishOperations(&self, hrresult: HRESULT) -> Result<()> {
        self.0.record(hrresult, false);
        Ok(())
    }
    fn PreRenameItem(&self, _: u32, _: Option<&IShellItem>, _: &PCWSTR) -> Result<()> {
        Ok(())
    }
    fn PostRenameItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: &PCWSTR,
        hrrename: HRESULT,
        _: Option<&IShellItem>,
    ) -> Result<()> {
        self.0.record(hrrename, true);
        Ok(())
    }
    fn PreMoveItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: Option<&IShellItem>,
        _: &PCWSTR,
    ) -> Result<()> {
        Ok(())
    }
    fn PostMoveItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: Option<&IShellItem>,
        _: &PCWSTR,
        hrmove: HRESULT,
        _: Option<&IShellItem>,
    ) -> Result<()> {
        self.0.record(hrmove, true);
        Ok(())
    }
    fn PreCopyItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: Option<&IShellItem>,
        _: &PCWSTR,
    ) -> Result<()> {
        Ok(())
    }
    fn PostCopyItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: Option<&IShellItem>,
        _: &PCWSTR,
        hrcopy: HRESULT,
        _: Option<&IShellItem>,
    ) -> Result<()> {
        self.0.record(hrcopy, true);
        Ok(())
    }
    fn PreDeleteItem(&self, _: u32, _: Option<&IShellItem>) -> Result<()> {
        Ok(())
    }
    fn PostDeleteItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        hrdelete: HRESULT,
        _: Option<&IShellItem>,
    ) -> Result<()> {
        self.0.record(hrdelete, true);
        Ok(())
    }
    fn PreNewItem(&self, _: u32, _: Option<&IShellItem>, _: &PCWSTR) -> Result<()> {
        Ok(())
    }
    fn PostNewItem(
        &self,
        _: u32,
        _: Option<&IShellItem>,
        _: &PCWSTR,
        _: &PCWSTR,
        _: u32,
        hrnew: HRESULT,
        _: Option<&IShellItem>,
    ) -> Result<()> {
        self.0.record(hrnew, true);
        Ok(())
    }
    fn UpdateProgress(&self, _: u32, _: u32) -> Result<()> {
        Ok(())
    }
    fn ResetTimer(&self) -> Result<()> {
        Ok(())
    }
    fn PauseTimer(&self) -> Result<()> {
        Ok(())
    }
    fn ResumeTimer(&self) -> Result<()> {
        Ok(())
    }
}
